using System.Text.Json;
using Antiphon.Server.Application.Core;
using Antiphon.Server.Application.Exceptions;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Microsoft.EntityFrameworkCore;

namespace Antiphon.Server.Infrastructure.Data;

internal sealed record TimingOwner(Guid Id, Guid? ProjectId, Guid? Session, int Attempt,
    DateTime CreatedAt, DateTime? CompletedAt);

internal readonly record struct TimingScope(bool Operator, Guid? ProjectId);

// The drain can lose a write even when the database itself is unavailable.
// Keep a bounded process-local warning until a later merge can persist it.
public sealed class TaskTimingLoss
{
    internal sealed class Pending(Guid task)
    {
        internal Guid Task { get; } = task;
        internal long Count;
        internal long Saving;
    }

    private readonly Dictionary<Guid, LinkedListNode<Pending>> _pending = [];
    private readonly LinkedList<Pending> _age = [];
    internal long Evicted { get; private set; }

    internal void Record(Guid task)
    {
        lock (_pending)
        {
            if (_pending.TryGetValue(task, out var entry))
            {
                _age.Remove(entry);
                _age.AddLast(entry);
            }
            else
            {
                if (_pending.Count == TaskTimingStore.Maximum)
                {
                    var oldest = _age.First!.Value;
                    _age.RemoveFirst();
                    _pending.Remove(oldest.Task);
                    Evicted += oldest.Count;
                }
                _pending.Add(task, entry = _age.AddLast(new Pending(task)));
            }
            entry.Value.Count++;
        }
    }

    internal long Count(Guid task)
    {
        lock (_pending) return _pending.GetValueOrDefault(task)?.Value.Count ?? 0;
    }
    internal bool Missing(Guid task) => Count(task) > 0;

    // One writer claims a snapshot. It stays visible until commit, and later drops stay pending.
    internal Pending? Claim(Guid task)
    {
        lock (_pending)
        {
            var item = _pending.GetValueOrDefault(task)?.Value;
            if (item == null || item.Saving != 0) return null;
            item.Saving = item.Count;
            return item;
        }
    }

    internal void Finish(Pending? item, bool committed)
    {
        if (item == null) return;
        lock (_pending)
        {
            if (committed) item.Count -= item.Saving;
            item.Saving = 0;
            if (item.Count == 0 && _pending.TryGetValue(item.Task, out var node) && node.Value == item)
            {
                _pending.Remove(item.Task);
                _age.Remove(node);
            }
        }
    }
}

public sealed class TaskTimingStore(DbContextOptions<AppDbContext> options, TimeProvider clock, TaskTimingLoss? loss = null)
{
    internal TaskTimingLoss Loss { get; } = loss ?? new();
    internal Action<int>? ImportRecordRead { get; init; }
    internal const int Attempts = 3;
    internal const int RetentionDays = 90;
    internal const int Maximum = 10000;
    internal int Capacity { get; init; } = Maximum;
    internal Func<AppDbContext, int, int, CancellationToken, Task>? AfterRead { get; init; }
    internal Func<CancellationToken, Task>? BeforeCommit { get; init; }
    private DateTime Now => clock.GetUtcNow().UtcDateTime;

    private static readonly System.Linq.Expressions.Expression<Func<AgentTask, TimingOwner>> Owner =
        t => new TimingOwner(t.Id, t.ProjectId, t.AgentSessionId, t.Attempt, t.CreatedAt,
                t.Status == AgentTaskStatus.Succeeded || t.Status == AgentTaskStatus.Failed || t.Status == AgentTaskStatus.Canceled
                    ? t.CompletedAt : null);

    // Task principal only. In particular do not accept the polling endpoint's anonymous fallback,
    // a session credential, or a delegation capability. This lookup never needs a Git workspace.
    internal async Task<TimingOwner> AuthenticateAsync(string? token, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(token)) throw new ForbiddenException("Task credential required.");
        await using var db = new AppDbContext(options);
        var hash = AgentTaskTokens.Hash(token);
        return await db.AgentTasks.Where(t => t.TokenHash == hash).Select(Owner).SingleOrDefaultAsync(ct)
            ?? throw new ForbiddenException("Task credential required.");
    }

    internal async Task<TimingOwner> OwnerAsync(Guid id, CancellationToken ct)
    {
        await using var db = new AppDbContext(options);
        return await db.AgentTasks.Where(t => t.Id == id).Select(Owner).SingleOrDefaultAsync(ct)
            ?? throw new NotFoundException("task", id);
    }

    internal async Task<TimingOwner> SettlementOwnerAsync(Guid task, Guid source, CancellationToken ct)
    {
        await using var db = new AppDbContext(options);
        return await db.AgentTaskEvents.Where(e => e.Id == source && e.AgentTaskId == task && e.TimingAttempt != null)
            .Select(e => new TimingOwner(task, e.AgentTask.ProjectId, e.TimingSessionId, e.TimingAttempt!.Value,
                e.AgentTask.CreatedAt, e.AgentTask.CompletedAt)).SingleAsync(ct);
    }

    internal async Task<int?> BindAsync(TimingOwner owner, TaskPhase input, string digest, bool imported, CancellationToken ct)
    {
        if (owner.Id != input.TaskId) throw new ForbiddenException("Wrong timing task.");
        if (input.AttemptId == owner.Session && input.Attempt == owner.Attempt) return owner.Attempt;
        if (input.Attempt is int attempt && attempt < owner.Attempt)
        {
            await using var db = new AppDbContext(options);
            if (imported && await db.AgentTaskEvents.AnyAsync(e => e.AgentTaskId == owner.Id
                && e.Type == AgentTaskEventType.Dispatched && e.TimingAttempt == attempt && e.TimingSessionId == input.AttemptId, ct))
                return attempt;
            var prior = await db.TaskTimingSummaries.Where(s => s.TaskId == owner.Id).Select(s => s.Payload).SingleOrDefaultAsync(ct);
            if (prior != null && TaskTimingBatch.Decode(prior).Any(b => b.Digest == digest)) return null; // Already stored. Do not reopen a historical key.
        }
        throw new ForbiddenException("Unproved timing attempt.");
    }

    // Optimistic per-task writes. Only first insertion needs a population lock. A retry owns a
    // fresh context so the observer can never flush or discard the dispatcher's tracked entities.
    internal async Task<string> MergeAsync(TimingOwner owner, TaskTimingBatch input, CancellationToken ct)
    {
        try { return await WriteAsync(owner, input, ct); }
        catch (ConflictException ex) when (ex.Code == "timing_conflict") { throw; }
        catch
        {
            Loss.Record(owner.Id);
            var pending = Loss.Claim(owner.Id);
            if (pending == null) throw;
            var committed = false;
            try
            {
                await using var db = new AppDbContext(options);
                committed = await db.TaskTimingSummaries.Where(s => s.TaskId == owner.Id)
                    .ExecuteUpdateAsync(set => set.SetProperty(s => s.Truncated, true)
                        .SetProperty(s => s.DroppedObservations, s => s.DroppedObservations + pending.Saving)
                        .SetProperty(s => s.Revision, s => s.Revision + 1), ct) == 1;
            }
            catch (Exception) { /* Preserve the original error and the process-local warning. */ }
            Loss.Finish(pending, committed);
            throw;
        }
    }

    private async Task<string> WriteAsync(TimingOwner owner, TaskTimingBatch input, CancellationToken ct)
    {
        for (var attempt = 1; attempt <= Attempts; attempt++)
        {
            await using var db = new AppDbContext(options);
            await using var transaction = await db.Database.BeginTransactionAsync(ct);
            var table = db.TaskTimingSummaries;
            var row = await table.SingleOrDefaultAsync(s => s.TaskId == owner.Id, ct);
            TaskTimingLoss.Pending? pending = null;
            var committed = false;
            try
            {
                if (AfterRead != null) await AfterRead(db, attempt, row?.Revision ?? 0, ct);
                if (row == null)
                {
                    await db.Database.ExecuteSqlRawAsync("SELECT pg_advisory_xact_lock(2103, 1)", ct);
                    if (await table.AnyAsync(s => s.TaskId == owner.Id, ct)) continue;
                    await MakeSpaceAsync(db, ct);
                    row = new TaskTimingSummary { TaskId = owner.Id, ProjectId = owner.ProjectId, StartedAt = owner.CreatedAt };
                    table.Add(row);
                }
                var batches = TaskTimingBatch.Decode(row.Payload);
                var prior = batches.FirstOrDefault(b => b.SameKey(input));
                if (prior != null && prior.Digest != input.Digest)
                    throw new ConflictException("A different timing batch already finished.", "timing_conflict");
                pending = Loss.Claim(owner.Id);
                if (prior != null && pending == null) return "replay";
                var payload = prior == null ? TaskTimingBatch.Encode([.. batches, input]) : row.Payload;
                row.DroppedObservations += (pending?.Saving ?? 0) + (payload == null ? 1 : 0);
                if (row.DroppedObservations > 0) row.Truncated = true;
                if (payload != null) row.Payload = payload;
                row.UpdatedAt = Now;
                if (owner.CompletedAt is DateTime completed && (row.CompletedAt == null || completed > row.CompletedAt))
                    row.CompletedAt = completed;
                row.Revision++;
                await db.SaveChangesAsync(ct);
                if (BeforeCommit != null) await BeforeCommit(ct);
                await transaction.CommitAsync(ct);
                committed = true;
                return prior != null ? "replay" : payload == null ? "truncated" : "stored";
            }
            catch (DbUpdateConcurrencyException) { }
            finally { Loss.Finish(pending, committed); }
        }
        throw new ConflictException("Timing summary write contention.", "timing_contention");
    }

    private async Task MakeSpaceAsync(AppDbContext db, CancellationToken ct)
    {
        var count = await db.TaskTimingSummaries.CountAsync(ct);
        var cutoff = Now.AddDays(-RetentionDays);
        var victims = await (from summary in db.TaskTimingSummaries
            join task in db.AgentTasks on summary.TaskId equals task.Id into tasks
            from task in tasks.DefaultIfEmpty()
            where task == null || task.Status > AgentTaskStatus.Blocked
            let terminal = task == null ? summary.CompletedAt : task.CompletedAt
            let age = terminal ?? summary.UpdatedAt
            where age <= cutoff || (count >= Capacity && terminal != null)
            orderby age
            select new { Summary = summary, Age = age }).Take(32).ToListAsync(ct);
        if (count >= Capacity && victims.Count == 0)
            throw new ServiceUnavailableException("Timing capacity reached.", "timing_full");
        db.TaskTimingSummaries.RemoveRange(victims.Where((s, i) => s.Age <= cutoff || i < count - Capacity + 1).Select(s => s.Summary));
    }

    private IQueryable<TaskTimingSummary> Scoped(AppDbContext db, TimingScope scope) =>
        db.TaskTimingSummaries.AsNoTracking().Where(t => scope.Operator || t.ProjectId == scope.ProjectId);

    internal async Task<object> TaskAsync(string key, TimingScope scope, CancellationToken ct)
    {
        await using var db = new AppDbContext(options);
        var tasks = db.AgentTasks.AsNoTracking().Where(t => scope.Operator || t.ProjectId == scope.ProjectId);
        var summaries = Scoped(db, scope);
        if (!Guid.TryParseExact(key, "D", out var id))
        {
            if (key.Length is < 8 or > 32 || !key.All(Uri.IsHexDigit))
                throw new ValidationException("id", "Use a full or short task ID.");
            var low = Guid.ParseExact(key.PadRight(32, '0'), "N");
            var high = Guid.ParseExact(key.PadRight(32, 'f'), "N");
            var ids = await tasks.Where(t => t.Id.CompareTo(low) >= 0 && t.Id.CompareTo(high) <= 0)
                .Select(t => t.Id).Take(2)
                .Union(summaries.Where(s => s.TaskId.CompareTo(low) >= 0 && s.TaskId.CompareTo(high) <= 0)
                    .Select(s => s.TaskId).Take(2)).Take(2).ToListAsync(ct);
            if (ids.Count > 1) throw new ConflictException("Ambiguous task ID.");
            id = ids.SingleOrDefault();
        }
        var row = await summaries.SingleOrDefaultAsync(t => t.TaskId == id, ct);
        var owner = await tasks.Where(t => t.Id == id).Select(t => new { t.CreatedAt, t.CompletedAt, t.ProjectId, t.Status, t.Attempt, t.AgentSessionId }).SingleOrDefaultAsync(ct);
        if (owner == null && row == null) throw new NotFoundException("task", key);
        var start = owner?.CreatedAt ?? row!.StartedAt;
        var end = owner == null ? row!.CompletedAt : owner.Status > AgentTaskStatus.Blocked ? owner.CompletedAt : null;
        var now = clock.GetUtcNow();
        var expired = end <= now.UtcDateTime.AddDays(-RetentionDays);
        var batches = row == null || expired ? [] : TaskTimingBatch.Decode(row.Payload);
        var facts = batches.SelectMany(b => b.Events).ToArray();
        var aligned = facts.Select(e => (e.Producer == "server", e.RunId)).Distinct().Count() <= 1
            && facts.All(e => e.Producer == "server");
        var view = TaskTimingProjection.Reduce(facts, start, end, now, aligned);
        var currentNote = owner == null || !facts.Any(e => e.Phase == "caller-delivery") ? null
            : await db.AgentTaskLandNotifications.Where(n => n.TaskId == id && n.Kind == LandNotificationKind.TaskCompletion)
                .OrderByDescending(n => n.CreatedAt).ThenByDescending(n => n.Id).Select(n => (Guid?)n.Id).FirstOrDefaultAsync(ct);
        var droppedObservations = (row?.DroppedObservations ?? 0) + Loss.Count(id);
        var coverage = expired ? "expired" : row?.Truncated == true || droppedObservations > 0 || facts.Any(e => e.Outcome == "truncated") ? "truncated"
            : !batches.Any() ? "missing"
            : batches.Any(b => b.Origin == "pending") || facts.Any(e => e.Outcome == "partial" || e.EndedAt == null) ? "partial" : "observed";
        return new
        {
            version = 1, taskId = id, projectId = owner?.ProjectId ?? row?.ProjectId, startedAt = start, endedAt = end,
            outcome = owner?.Status.ToString() ?? "unknown", coverage, droppedObservations,
            delivery = currentNote != null && facts.Any(e => e.Phase == "caller-delivery" && e.OperationId == currentNote
                && e.Attempt == owner!.Attempt && e.AttemptId == owner.AgentSessionId) ? "confirmed" : "unknown",
            checkpoint = batches.Any(b => b.Origin != "server") ? coverage : "missing",
            view.Wall, view.Phases, view.Events,
            ageSeconds = view.AgeSeconds ?? (end == null && now.UtcDateTime >= start ? (now.UtcDateTime - start).TotalSeconds : (double?)null),
            provenance = batches.Select(b => new { b.Digest, b.Origin }),
            runs = batches.Where(b => b.Events[0].RunId != null).Select(b =>
            {
                var terminal = b.Events.Last();
                return new { terminal.RunId, terminal.Attempt, terminal.AttemptId, Outcome = b.Origin == "pending" ? "partial" : terminal.Outcome,
                    wall = TaskTimingProjection.Reduce(b.Events, terminal.StartedAt, b.Origin == "pending" ? null : terminal.EndedAt, now,
                        terminal.Phase == "terminal", terminal.AdmissionOnlySeconds).Wall };
            }),
        };
    }

    internal async Task<object> TopAsync(TimingScope scope, string? project, DateTimeOffset since, int offset,
        int limit, CancellationToken ct)
    {
        if (limit is < 1 or > 100 || offset < 0 || since > clock.GetUtcNow() || since < clock.GetUtcNow().AddDays(-RetentionDays - 1))
            throw new ValidationException("window", "Invalid timing window or page.");
        await using var db = new AppDbContext(options);
        Guid? projectId = null;
        if (project != null)
        {
            if (Guid.TryParse(project, out var id))
            {
                projectId = await db.Boards.Where(b => b.Id == id && (scope.Operator || b.ProjectId == scope.ProjectId))
                    .Select(b => (Guid?)b.ProjectId).SingleOrDefaultAsync(ct) ?? id;
            }
            else
            {
                var matches = await db.Boards.Where(b => (scope.Operator || b.ProjectId == scope.ProjectId)
                    && (b.CardFilesDirectorySlug == project || b.Name == project)).Select(b => b.ProjectId).Distinct().Take(2).ToListAsync(ct);
                if (matches.Count != 1) throw new ValidationException("project", "Unknown or ambiguous project.");
                projectId = matches[0];
            }
            if (!scope.Operator && scope.ProjectId != projectId) throw new ForbiddenException("Project outside timing scope.");
        }
        var totals = new Dictionary<string, double>();
        var floor = since.UtcDateTime;
        var cutoff = Now.AddDays(-RetentionDays);
        var inputs = Scoped(db, scope).Where(s => s.UpdatedAt >= floor && (s.CompletedAt == null || s.CompletedAt > cutoff)
            && (projectId == null || s.ProjectId == projectId)).OrderByDescending(s => s.UpdatedAt).ThenBy(s => s.TaskId);
        int count = 0;
        bool partial = false, truncated = false;
        var indexes = inputs.Take(Maximum).Select(s => new
        {
            s.TaskId, s.Truncated, Header = s.Payload.Substring(0, s.Payload.IndexOf("\n") + 1),
        });
        await foreach (var row in indexes.AsAsyncEnumerable().WithCancellation(ct))
        {
            count++;
            truncated |= row.Truncated || Loss.Missing(row.TaskId);
            if (row.Header.Length == 0) { partial = true; continue; }
            var index = JsonSerializer.Deserialize<TaskTimingBatch.Index>(row.Header, TaskPhase.Json)!;
            truncated |= index.Truncated;
            partial |= index.Partial;
            foreach (var price in index.Costs)
                if (price.T >= since.UtcTicks)
                    totals[price.P] = totals.GetValueOrDefault(price.P) + price.S;
        }
        var items = totals.OrderByDescending(p => p.Value).ThenBy(p => p.Key, StringComparer.Ordinal).Skip(offset).Take(limit)
            .Select(p => new { phase = p.Key, seconds = p.Value });
        return new { version = 1, since, projectId, count, coverage = truncated ? "truncated" : partial ? "partial" : "observed", items,
            next = (int?)(offset < totals.Count - limit ? offset + limit : null) };
    }
}
