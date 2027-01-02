using System.Diagnostics;
using System.Globalization;
using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Exceptions;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Npgsql;
using OwnerFacts = Antiphon.Server.Application.Services.WorkspaceReservationLiveness.OwnerFacts;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Antiphon.Server.Infrastructure.Data;

public sealed class WorkspaceReservationJournal(
    IServiceScopeFactory scopes,
    TimeProvider clock,
    IOptions<WorktreeResidueSettings>? settings = null,
    IOptions<WorkspaceAdmissionSettings>? admissionSettings = null,
    ILogger<WorkspaceReservationJournal>? logger = null) : IWorkspaceReservationJournal
{
    /// <summary>CARD-0664 D-9: <c>WorktreeResidue:LaunchGraceMinutes</c>, clamped to at least one minute.</summary>
    private TimeSpan LaunchGrace => TimeSpan.FromMinutes(Math.Max(1, settings?.Value.LaunchGraceMinutes ?? 15));

    public async Task<IReadOnlyList<WorkspaceReservationSnapshot>> ReadActiveAsync(WorkspaceReservationKey key, CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var rows = await db.WorkspaceUseReservations.AsNoTracking()
            .Where(r => r.Active)
            .ToListAsync(ct);
        return (await OverlapAsync(db, rows, key, null, ct)).Select(ToSnapshot).ToList();
    }

    public async Task<IReadOnlyList<WorkspaceReservationSnapshot>> ReadActiveAsync(
        WorkspaceReservationKey key, bool liveOwnersOnly, CancellationToken ct)
    {
        if (!liveOwnersOnly) return await ReadActiveAsync(key, ct);
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var active = await db.WorkspaceUseReservations.AsNoTracking()
            .Where(r => r.Active)
            .ToListAsync(ct);
        var rows = await OverlapAsync(db, active, key, null, ct);
        var orphaned = await FindOrphanedLaunchRowsAsync(db, rows, LaunchGrace, ct);
        return rows.Where(r => !orphaned.Contains(r)).Select(ToSnapshot).ToList();
    }

    public async Task<WorkspaceReservationCommitResult> TryAdmitConsumerAsync(WorkspaceReservationCommand command, CancellationToken ct,
        WorkspaceAdmissionWaitPolicy admissionWait = WorkspaceAdmissionWaitPolicy.Background)
    {
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        using var admissionLock = new AdmissionLock(admissionSettings, logger, admissionWait);
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        await admissionLock.AcquireAsync(db, ct);
        // Every retired worktree keeps its fence, so these are thousands of rows, read under the admission lock to be
        // compared and nothing else: only the compared columns, and not tracked.
        var blocking = await db.WorkspaceUseReservations.AsNoTracking()
            .Where(r => r.Active && (r.Kind == WorkspaceReservationKind.Retirement || r.Kind == WorkspaceReservationKind.HistoricalFence))
            .Select(r => new WorkspaceUseReservation
            {
                CanonicalPath = r.CanonicalPath, SourceFullRef = r.SourceFullRef, CommonDirectory = r.CommonDirectory,
                TaskId = r.TaskId,
            })
            .ToListAsync(ct);
        if ((await OverlapAsync(db, blocking, command.Key, command.TaskId, ct)).Count != 0)
        {
            await tx.RollbackAsync(ct);
            return new(false, null, "workspace_reserved");
        }

        var now = clock.GetUtcNow().UtcDateTime;
        var key = command.Key.Normalized();
        if (command is { ReplacesTaskLaunches: true, Kind: WorkspaceReservationKind.Launch, TaskId: { } taskId, SessionId: null }
            && await RenewTaskLaunchAsync(db, key, taskId, now, ct) is { } renewed)
        {
            await tx.CommitAsync(ct);
            return new(true, ToSnapshot(renewed), null);
        }

        var row = new WorkspaceUseReservation
        {
            Id = Guid.CreateVersion7(), // in time order, like the transcript entries
            Generation = 1,
            CanonicalPath = key.CanonicalPath,
            SourceFullRef = key.SourceFullRef,
            CommonDirectory = key.CommonDirectory,
            TaskId = command.TaskId,
            SessionId = command.SessionId,
            RetirementId = command.RetirementId,
            Kind = command.Kind,
            CreatedAt = now,
            Active = true,
        };
        db.WorkspaceUseReservations.Add(row);
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return new(true, ToSnapshot(row), null);
    }

    /// <summary>
    /// A held task is claimed again every few seconds. Its active row at the same key is renewed instead of replaced, so
    /// retries do not add rows. The new generation keeps every release that was decided on the earlier claim away from it.
    /// Session rows and other keys are other consumers. Runs under the admission lock; null when there is no such row.
    /// </summary>
    private static async Task<WorkspaceUseReservation?> RenewTaskLaunchAsync(
        AppDbContext db, WorkspaceReservationKey key, Guid taskId, DateTime now, CancellationToken ct)
    {
        var mine = db.WorkspaceUseReservations.Where(r => r.Active && r.Kind == WorkspaceReservationKind.Launch
            && r.CanonicalPath == key.CanonicalPath && r.SourceFullRef == key.SourceFullRef
            && r.CommonDirectory == key.CommonDirectory
            && r.TaskId == taskId && r.SessionId == null);
        while (true)
        {
            // The second row only tells whether there is an older one to end.
            var newest = await mine.AsNoTracking()
                .OrderByDescending(r => r.CreatedAt).ThenBy(r => r.Id)
                .Take(2).ToListAsync(ct);
            if (newest.Count == 0) return null;
            var row = newest[0];
            // A release does not take the admission lock, so the row may have ended since it was read.
            if (await mine.Where(r => r.Id == row.Id && r.Generation == row.Generation)
                    .ExecuteUpdateAsync(set => set
                        .SetProperty(r => r.Generation, row.Generation + 1)
                        .SetProperty(r => r.CreatedAt, now), ct) == 0)
                continue;
            row.Generation++;
            row.CreatedAt = now;
            // An older server left one row per try, so there can be very many: one statement, as the lock is held.
            if (newest.Count > 1)
                await mine.Where(r => r.Id != row.Id).ExecuteUpdateAsync(set => set
                    .SetProperty(r => r.Active, false)
                    .SetProperty(r => r.ReleasedAt, now), ct);
            return row;
        }
    }

    public async Task<WorkspaceReservationCommitResult> TryClaimRetirementAsync(WorkspaceReservationCommand command, CancellationToken ct,
        WorkspaceAdmissionWaitPolicy admissionWait = WorkspaceAdmissionWaitPolicy.Background)
    {
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        using var admissionLock = new AdmissionLock(admissionSettings, logger, admissionWait);
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        await admissionLock.AcquireAsync(db, ct);
        var existing = await db.WorkspaceUseReservations
            .Where(r => r.Active)
            .ToListAsync(ct);
        var overlap = await OverlapAsync(db, existing, command.Key, command.TaskId, ct);
        // CARD-0664 D-1: an orphaned Launch row (owner ended or missing, past grace) no longer
        // blocks, and the claim releases it on sight in its own transaction.
        var orphaned = await FindOrphanedLaunchRowsAsync(db, overlap, LaunchGrace, ct);
        if (orphaned.Count > 0)
        {
            Release(orphaned);
            await db.SaveChangesAsync(ct);
            overlap = overlap.Except(orphaned).ToList();
        }

        if (overlap.Any(r => r.Kind != WorkspaceReservationKind.Retirement || r.RetirementId != command.RetirementId))
        {
            await tx.CommitAsync(ct);
            return new(false, null, "workspace_in_use");
        }

        var mine = overlap.FirstOrDefault(r => r.Kind == WorkspaceReservationKind.Retirement && r.RetirementId == command.RetirementId);
        if (mine is not null)
        {
            await tx.CommitAsync(ct);
            return new(true, ToSnapshot(mine), null);
        }

        var key = command.Key.Normalized();
        var row = new WorkspaceUseReservation
        {
            Id = Guid.CreateVersion7(), // in time order, like the transcript entries
            Generation = 1,
            CanonicalPath = key.CanonicalPath,
            SourceFullRef = key.SourceFullRef,
            CommonDirectory = key.CommonDirectory,
            TaskId = command.TaskId,
            RetirementId = command.RetirementId,
            Kind = WorkspaceReservationKind.Retirement,
            CreatedAt = clock.GetUtcNow().UtcDateTime,
            Active = true,
        };
        db.WorkspaceUseReservations.Add(row);
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return new(true, ToSnapshot(row), null);
    }

    public async Task InvalidateUnclaimedReleaseAsync(Guid taskId, CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var rows = await db.TaskWorktreeRetirements
            .Where(r => r.TaskId == taskId && r.Active && r.State == WorktreeRetirementState.Released && r.ClaimedAt == null)
            .ToListAsync(ct);
        foreach (var row in rows)
        {
            row.Active = false;
            row.State = WorktreeRetirementState.Revoked;
            row.UpdatedAt = clock.GetUtcNow().UtcDateTime;
            row.ConcurrencyToken = Guid.NewGuid();
        }

        if (rows.Count > 0) await db.SaveChangesAsync(ct);
    }

    public async Task ReleaseConsumerAsync(Guid reservationId, int generation, CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        await ReleaseGenerationsAsync(db, [new WorkspaceUseReservation { Id = reservationId, Generation = generation }], ct);
    }

    /// <summary>
    /// Owner-end release: no grace, but still the owner-liveness rule, so a row admitted by a
    /// racing requeue (task live again) or naming a second, still-live owner stays active.
    /// </summary>
    public Task ReleaseTaskConsumersAsync(Guid taskId, CancellationToken ct) =>
        ReleaseEndedOwnerRowsAsync(r => r.TaskId == taskId, ct);

    public Task ReleaseSessionConsumersAsync(Guid sessionId, CancellationToken ct) =>
        ReleaseEndedOwnerRowsAsync(r => r.SessionId == sessionId, ct);

    public async Task<int> ReleaseOrphanedConsumersAsync(CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var rows = await db.WorkspaceUseReservations.AsNoTracking()
            .Where(r => r.Active && r.Kind == WorkspaceReservationKind.Launch)
            .ToListAsync(ct);
        var orphaned = await FindOrphanedLaunchRowsAsync(db, rows, LaunchGrace, ct);
        return await ReleaseGenerationsAsync(db, orphaned, ct);
    }

    private async Task ReleaseEndedOwnerRowsAsync(
        System.Linq.Expressions.Expression<Func<WorkspaceUseReservation, bool>> owner, CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var rows = await db.WorkspaceUseReservations.AsNoTracking()
            .Where(r => r.Active && r.Kind == WorkspaceReservationKind.Launch)
            .Where(owner)
            .ToListAsync(ct);
        var ended = await FindOrphanedLaunchRowsAsync(db, rows, TimeSpan.Zero, ct);
        await ReleaseGenerationsAsync(db, ended, ct);
    }

    /// <summary>The <c>Launch</c> rows among <paramref name="rows"/> that D-1 says no longer block.</summary>
    private async Task<List<WorkspaceUseReservation>> FindOrphanedLaunchRowsAsync(
        AppDbContext db, IReadOnlyCollection<WorkspaceUseReservation> rows, TimeSpan grace, CancellationToken ct)
    {
        var launches = rows.Where(r => r.Kind == WorkspaceReservationKind.Launch).ToList();
        if (launches.Count == 0) return [];
        var taskIds = launches.Where(r => r.TaskId is not null).Select(r => r.TaskId!.Value).Distinct().ToList();
        var sessionIds = launches.Where(r => r.SessionId is not null).Select(r => r.SessionId!.Value).Distinct().ToList();
        var tasks = taskIds.Count == 0
            ? []
            : await db.AgentTasks.AsNoTracking()
                .Where(t => taskIds.Contains(t.Id))
                .Select(t => new { t.Id, t.Status, t.LandRequestedAt })
                .ToDictionaryAsync(t => t.Id, ct);
        var sessions = sessionIds.Count == 0
            ? []
            : await db.AgentSessions.AsNoTracking()
                .Where(s => sessionIds.Contains(s.Id))
                .Select(s => new { s.Id, s.Status })
                .ToDictionaryAsync(s => s.Id, s => s.Status, ct);
        var now = clock.GetUtcNow().UtcDateTime;
        return launches.Where(r =>
        {
            var task = r.TaskId is Guid tid && tasks.TryGetValue(tid, out var t) ? t : null;
            SessionStatus? session = r.SessionId is Guid sid && sessions.TryGetValue(sid, out var s) ? s : null;
            var facts = new OwnerFacts(
                task is not null, task?.Status, task?.LandRequestedAt is not null,
                session is not null, session);
            return !WorkspaceReservationLiveness.Blocks(r.Kind, r.RetirementId, null, r.CreatedAt, now, grace, facts);
        }).ToList();
    }

    /// <summary>
    /// Releases the rows as they were read: a row that was renewed since belongs to a newer claim and stays. Takes no
    /// admission lock, so it may meet a renewal, which holds the task's newest row and then wants the older ones. The
    /// statement over several rows therefore passes over a row that is held, and each of those is released on its own:
    /// nothing here waits while it holds another row.
    /// </summary>
    private async Task<int> ReleaseGenerationsAsync(
        AppDbContext db, IReadOnlyList<WorkspaceUseReservation> rows, CancellationToken ct)
    {
        if (rows.Count == 0) return 0;
        var now = clock.GetUtcNow().UtcDateTime;
        if (rows.Count == 1) return await ReleaseGenerationAsync(db, rows[0], now, ct);
        var ids = rows.Select(r => r.Id).ToArray();
        var generations = rows.Select(r => r.Generation).ToArray();
        var released = await db.Database.ExecuteSqlAsync($"""
            UPDATE "WorkspaceUseReservations" AS r
            SET "Active" = FALSE, "ReleasedAt" = {now}
            FROM (
                SELECT w."Id"
                FROM "WorkspaceUseReservations" AS w
                JOIN unnest({ids}, {generations}) AS seen(id, generation)
                    ON w."Id" = seen.id AND w."Generation" = seen.generation
                WHERE w."Active"
                FOR UPDATE OF w SKIP LOCKED
            ) AS free
            WHERE r."Id" = free."Id"
            """, ct);
        if (released == rows.Count) return released;
        var left = (await db.WorkspaceUseReservations.AsNoTracking()
            .Where(r => r.Active && ids.Contains(r.Id)).Select(r => r.Id).ToListAsync(ct)).ToHashSet();
        foreach (var row in rows.Where(r => left.Contains(r.Id)))
            released += await ReleaseGenerationAsync(db, row, now, ct);
        return released;
    }

    private static Task<int> ReleaseGenerationAsync(
        AppDbContext db, WorkspaceUseReservation row, DateTime now, CancellationToken ct) =>
        db.WorkspaceUseReservations
            .Where(r => r.Id == row.Id && r.Active && r.Generation == row.Generation)
            .ExecuteUpdateAsync(set => set.SetProperty(r => r.Active, false).SetProperty(r => r.ReleasedAt, now), ct);

    private void Release(IEnumerable<WorkspaceUseReservation> rows)
    {
        var now = clock.GetUtcNow().UtcDateTime;
        foreach (var row in rows)
        {
            row.Active = false;
            row.ReleasedAt = now;
        }
    }

    private static WorkspaceReservationSnapshot ToSnapshot(WorkspaceUseReservation row) =>
        new(row.Id, row.Generation, row.Kind, row.TaskId, row.SessionId, row.RetirementId, row.Active);

    private static bool Same(WorkspaceUseReservation row, WorkspaceReservationKey key) =>
        WorkspaceReservationKey.Same(row.CanonicalPath, row.SourceFullRef, row.CommonDirectory, key);

    // RefOnly identities distinguish task ownership, but they cannot make the same
    // repository/ref independently writable. Keep the established Checkout path rule;
    // when either owner is recorded RefOnly, also fence an exact nonempty full ref.
    private static async Task<List<WorkspaceUseReservation>> OverlapAsync(AppDbContext db,
        IReadOnlyList<WorkspaceUseReservation> rows, WorkspaceReservationKey key, Guid? taskId, CancellationToken ct)
    {
        var normalized = key.Normalized();
        // CARD-1767: the RefOnly fence is false when the normalized ref is empty, so the
        // owner SELECT cannot change the Same() result. No cache: the skip is exact.
        if (normalized.SourceFullRef.Length == 0)
            return rows.Where(r => Same(r, normalized)).ToList();

        // Same is unconditional. Only the remaining rows on this exact repository/ref
        // can depend on either owner's kind. Keep input order, including repeated owners.
        var candidates = new List<(WorkspaceUseReservation Row, bool Same)>();
        var owners = new HashSet<Guid>();
        foreach (var row in rows)
        {
            if (Same(row, normalized))
            {
                candidates.Add((row, true));
                continue;
            }
            if (WorkspaceReservationKey.NormalizeRef(row.SourceFullRef) != normalized.SourceFullRef
                || !WorkspaceReservationKey.PathsEqual(
                    WorkspaceReservationKey.NormalizeRepository(row.CommonDirectory, row.CanonicalPath), normalized.CommonDirectory))
                continue;

            candidates.Add((row, false));
            if (row.TaskId is Guid id) owners.Add(id);
            // A RefOnly requester also fences a session-only reservation.
            if (taskId is Guid requester) owners.Add(requester);
        }

        var refOwners = new HashSet<Guid>();
        if (owners.Count > 0)
        {
            var ids = owners.ToArray();
            refOwners = await db.AgentTasks.AsNoTracking()
                .Where(t => ids.Contains(t.Id) && t.DesktopWorkspaceKind == DesktopWorkspaceKind.RefOnly)
                .Select(t => t.Id).ToHashSetAsync(ct);
        }
        var requestingRefOwner = taskId is Guid owner && refOwners.Contains(owner);
        return candidates.Where(c => c.Same || requestingRefOwner
                || c.Row.TaskId is Guid rowOwner && refOwners.Contains(rowOwner))
            .Select(c => c.Row).ToList();
    }

    // Declare the observation outside the owning transaction so disposal measures through
    // transaction cleanup on both commit and rollback. CardDone measures through its transaction cleanup as well.
    internal sealed class AdmissionLock(IOptions<WorkspaceAdmissionSettings>? settings, ILogger? logger,
        WorkspaceAdmissionWaitPolicy admissionWait = WorkspaceAdmissionWaitPolicy.Background) : IDisposable
    {
        private long? _acquiredAt;
        private double _waitMilliseconds;

        internal async Task AcquireAsync(AppDbContext db, CancellationToken ct)
        {
            var interactive = admissionWait == WorkspaceAdmissionWaitPolicy.Interactive;
            var sql = interactive ? BoundedLockSql() : "SELECT pg_advisory_xact_lock(1017, 459)";
            var waitStarted = Stopwatch.GetTimestamp();
            try
            {
                if (admissionWait == WorkspaceAdmissionWaitPolicy.Immediate)
                {
                    var acquired = await db.Database.SqlQueryRaw<bool>(
                        """SELECT pg_try_advisory_xact_lock(1017, 459) AS "Value" """).SingleAsync(ct);
                    if (!acquired)
                        throw new WorkspaceAdmissionBusyException(new TimeoutException("The workspace admission lock is held."));
                }
                else
                {
                    await db.Database.ExecuteSqlRawAsync(sql, ct);
                }
                _acquiredAt = Stopwatch.GetTimestamp();
            }
            catch (PostgresException ex) when (interactive && ex.SqlState == PostgresErrorCodes.LockNotAvailable)
            {
                throw new WorkspaceAdmissionBusyException(ex);
            }
            finally
            {
                _waitMilliseconds = Stopwatch.GetElapsedTime(waitStarted, _acquiredAt ?? Stopwatch.GetTimestamp()).TotalMilliseconds;
                if (!_acquiredAt.HasValue)
                {
                    WarnOnSlowWait(acquired: false);
                    logger?.LogDebug("Workspace admission lock unavailable after {WaitMilliseconds} ms", _waitMilliseconds);
                }
            }
        }

        private string BoundedLockSql()
        {
            // PostgreSQL does not bind parameters inside a DO body. Substitute only an
            // invariant integer and keep a shorter existing timeout for this wait.
            var timeout = Math.Clamp(
                settings?.Value.LockTimeoutMilliseconds ?? WorkspaceAdmissionSettings.DefaultLockTimeoutMilliseconds,
                WorkspaceAdmissionSettings.MinimumLockTimeoutMilliseconds,
                WorkspaceAdmissionSettings.MaximumLockTimeoutMilliseconds).ToString(CultureInfo.InvariantCulture);
            return $$"""
                DO $admission$
                DECLARE
                    previous_timeout text := current_setting('lock_timeout');
                BEGIN
                    IF previous_timeout::interval = interval '0 seconds'
                        OR previous_timeout::interval > interval '{{timeout}} milliseconds' THEN
                        PERFORM set_config('lock_timeout', '{{timeout}}ms', true);
                    END IF;
                    PERFORM pg_advisory_xact_lock(1017, 459);
                    PERFORM set_config('lock_timeout', previous_timeout, true);
                END;
                $admission$;
                """;
        }

        internal void Released()
        {
            if (_acquiredAt is not long acquiredAt)
                return;
            _acquiredAt = null;
            var holdMilliseconds = Stopwatch.GetElapsedTime(acquiredAt).TotalMilliseconds;
            WarnOnSlowWait(acquired: true);
            logger?.LogDebug("Workspace admission lock released after waiting {WaitMilliseconds} ms and holding {HoldMilliseconds} ms",
                _waitMilliseconds, holdMilliseconds);
        }

        private void WarnOnSlowWait(bool acquired)
        {
            if (_waitMilliseconds > 1_000)
                logger?.LogWarning("Workspace admission lock wait exceeded one second ({WaitMilliseconds} ms, acquired={Acquired})",
                    _waitMilliseconds, acquired);
        }

        public void Dispose() => Released();
    }
}
