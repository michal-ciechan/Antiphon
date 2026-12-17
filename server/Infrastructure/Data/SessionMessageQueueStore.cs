using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
using Antiphon.Server.Application.Exceptions;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Domain.Entities;
using Antiphon.SessionRunner.Contracts;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using Npgsql;

namespace Antiphon.Server.Infrastructure.Data;

/// <summary>
/// CARD-1729 Phase 9, round (d): <see cref="ISessionMessageQueueStore"/> over the caller's context.
/// Each query is the one <c>SessionMessageQueueService</c> ran. Partials share <see cref="db"/>.
/// </summary>
public sealed partial class SessionMessageQueueStore : ISessionMessageQueueStore
{
    private readonly AppDbContext db;
    private DbUpdateException? uniqueViolation;

    public SessionMessageQueueStore(AppDbContext db)
    {
        this.db = db;
        UnitOfWork = new EfUnitOfWork(db);
        Replies = new AgentTaskReplyStore(db);
        DeliveryProfiles = new SessionDeliveryProfileStore(db);
        Spills = new RemoteSpillCourierStore(db);
        SupervisionNotices = new TaskSupervisionNoticeStore(db);
        BootHistory = new BootPromptDeliveryHistoryStore(db);
        Checks = new AgentTaskCheckStore(db);
        Owners = new SessionOwnerLookupStore(db);
        BootReplies = new BootReplyStore(db);
        RowLocks = new EfRowLocks(db);
        SetBased = new EfSetBasedWriter(db);
    }

    public IUnitOfWork UnitOfWork { get; }

    public IRunnerSlotStore RunnerSlots => new RunnerSlotStore(db);

    public IAgentTaskReplyStore Replies { get; }

    public ISessionDeliveryProfileStore DeliveryProfiles { get; }

    public IRemoteSpillCourierStore Spills { get; }

    public ITaskSupervisionNoticeStore SupervisionNotices { get; }

    public IBootPromptDeliveryHistoryStore BootHistory { get; }

    public IAgentTaskCheckStore Checks { get; }

    public ISessionOwnerLookupStore Owners { get; }

    public IBootReplyStore BootReplies { get; }

    public IRowLocks RowLocks { get; }

    public ISetBasedWriter SetBased { get; }

    public bool InTransaction => db.Database.CurrentTransaction is not null;

    public bool HasChanges => db.ChangeTracker.HasChanges();

    public Task<ITransactionScope> BeginAsync(CancellationToken ct) =>
        UnitOfWork.BeginAsync(ct, joinExisting: false);

    public Task<ITransactionScope> BeginOrJoinAsync(CancellationToken ct) =>
        UnitOfWork.BeginAsync(ct, joinExisting: true);

    public Task SaveAsync(CancellationToken ct) => db.SaveChangesAsync(ct);

    public async Task<bool> TrySaveUniqueAsync(CancellationToken ct)
    {
        try
        {
            await db.SaveChangesAsync(ct);
            return true;
        }
        catch (DbUpdateException ex) when (ex.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation })
        {
            uniqueViolation = ex;
            return false;
        }
    }

    public void RethrowUnique()
    {
        if (uniqueViolation is null)
            throw new InvalidOperationException("No unique violation is stored.");
        ExceptionDispatchInfo.Capture(uniqueViolation).Throw();
    }

    public void Discard() => db.ChangeTracker.Clear();

    public void Add(object entity) => db.Add(entity);

    public void Remove(object entity) => db.Remove(entity);

    public void Detach(object entity) => db.Entry(entity).State = EntityState.Detached;

    public void DetachTracked<TEntity>() where TEntity : class
    {
        foreach (var entry in db.ChangeTracker.Entries<TEntity>().ToList())
            entry.State = EntityState.Detached;
    }

    public Task ReloadAsync(object entity, CancellationToken ct) => db.Entry(entity).ReloadAsync(ct);

    private void DetachAdded()
    {
        foreach (var entry in db.ChangeTracker.Entries().ToList())
        {
            if (entry.State == EntityState.Added)
                entry.State = EntityState.Detached;
        }
    }

    public async Task DiscardUncommittedBriefAsync(AgentTask? task)
    {
        DetachAdded();
        if (task is null)
            return;
        var tracked = db.Entry(task);
        if (tracked.State == EntityState.Detached)
            return;
        try
        {
            await tracked.ReloadAsync(CancellationToken.None);
        }
        catch (Exception)
        {
            tracked.State = EntityState.Detached;
        }
    }

    public ITrackedValues CaptureValues(object entity) =>
        new TrackedValues(db.Entry(entity).CurrentValues.Clone());

    public void RestoreValues(object entity, ITrackedValues values)
    {
        if (values is not TrackedValues tracked)
            throw new InvalidOperationException("The value snapshot is not from this store.");
        db.Entry(entity).CurrentValues.SetValues(tracked.Values);
    }

    public Task LockSessionIdAsync(Guid sessionId, CancellationToken ct) =>
        db.Database.ExecuteSqlInterpolatedAsync(
            $"""SELECT "Id" FROM "AgentSessions" WHERE "Id" = {sessionId} FOR UPDATE""", ct);

    public async Task<AgentSession?> LockSessionRowAsync(Guid sessionId, CancellationToken ct) =>
        await db.AgentSessions.FromSqlInterpolated(
            $"""SELECT * FROM "AgentSessions" WHERE "Id" = {sessionId} FOR UPDATE""")
            .SingleOrDefaultAsync(ct);

    public Task LockAgentTaskAsync(Guid taskId, CancellationToken ct) =>
        db.Database.ExecuteSqlInterpolatedAsync(
            $"""SELECT 1 FROM "AgentTasks" WHERE "Id" = {taskId} FOR UPDATE""", ct);

    public async Task<bool> IsWorkingAsync(Guid sessionId, CancellationToken ct, string caller) =>
        (await IsWorkingBatchAsync([sessionId], ct, caller))[sessionId];

    public Task<IReadOnlyDictionary<Guid, bool>> IsWorkingBatchAsync(
        IReadOnlyCollection<Guid> sessionIds, CancellationToken ct, string caller) =>
        TranscriptWorkingStateQuery.ReadAsync(db, sessionIds, ct, caller);

    public static async Task<bool> IsWorkingAsync(AppDbContext db, Guid sessionId, CancellationToken ct,
        [CallerFilePath] string callerFile = "", [CallerMemberName] string callerMember = "") =>
        (await IsWorkingBatchAsync(db, [sessionId], ct, callerFile, callerMember))[sessionId];

    public static Task<IReadOnlyDictionary<Guid, bool>> IsWorkingBatchAsync(
        AppDbContext db, IReadOnlyCollection<Guid> sessionIds, CancellationToken ct,
        [CallerFilePath] string callerFile = "", [CallerMemberName] string callerMember = "") =>
        TranscriptWorkingStateQuery.ReadAsync(db, sessionIds, ct, CallerTag(callerFile, callerMember));

    public async Task<bool> HasTerminalCapacityHoldAsync(Guid sessionId, CancellationToken ct)
    {
        var lastPromptSeq = await db.TranscriptEntries
            .Where(t => t.AgentSessionId == sessionId && t.Kind == TranscriptKinds.UserPrompt)
            .MaxAsync(t => (long?)t.Sequence, ct) ?? 0;

        return await db.ApiErrorRecoveries
            .AnyAsync(r => r.AgentSessionId == sessionId
                && r.StubSequence > lastPromptSeq
                && r.ResolvedReason != null
                && (r.ResolvedReason == ApiErrorRecoveryReasons.WallModelPaused
                    || r.ResolvedReason == ApiErrorRecoveryReasons.WallParked
                    || r.ResolvedReason == ApiErrorRecoveryReasons.NeedsHuman
                    || r.ResolvedReason == ApiErrorRecoveryReasons.UnknownExhausted
                    || r.ResolvedReason == CheckCompactionContinuationStore.WallUnparsedFailureReason), ct);
    }

    public Task ApplyCompletionStampAsync(Guid taskId, string? digest, DateTime queuedAt, CancellationToken ct) =>
        CompletionNoteStamp.ApplyAsync(db, taskId, digest, queuedAt, ct);

    public Task RecordCompletionReceiptsAsync(IEnumerable<SessionQueuedMessage> messages, CancellationToken ct) =>
        CompletionNoteStamp.RecordReceiptsAsync(db, messages, ct);

    public async Task<T> WithinStatementTimeoutAsync<T>(Func<Task<T>> work, CancellationToken ct)
    {
        try
        {
            return await work();
        }
        catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.QueryCanceled && !ct.IsCancellationRequested)
        {
            throw new QueueStatementTimeoutException();
        }
    }

    private static string CallerTag(string file, string member)
    {
        var name = file[(file.LastIndexOfAny(['/', '\\']) + 1)..];
        if (name.EndsWith(".cs", StringComparison.OrdinalIgnoreCase)) name = name[..^3];
        var source = DbCommandMetrics.TagSegment(name);
        var caller = DbCommandMetrics.TagSegment(member);
        return source[..Math.Min(source.Length, 20)] + "." + caller[..Math.Min(caller.Length, 20)];
    }

    private sealed class TrackedValues(PropertyValues values) : ITrackedValues
    {
        public PropertyValues Values { get; } = values;
    }
}
