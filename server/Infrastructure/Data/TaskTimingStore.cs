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

public sealed class TaskTimingStore(DbContextOptions<AppDbContext> options, TimeProvider clock)
{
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

    internal async Task<int> BindAsync(TimingOwner owner, TaskPhase input, CancellationToken ct)
    {
        if (owner.Id != input.TaskId) throw new ForbiddenException("Wrong timing task.");
        if (input.AttemptId == owner.Session && (input.Attempt == null || input.Attempt == owner.Attempt))
            return owner.Attempt;
        if (input.Attempt is int attempt && attempt < owner.Attempt)
        {
            await using var db = new AppDbContext(options);
            if (await db.AgentTaskEvents.AnyAsync(e => e.AgentTaskId == owner.Id && e.Type == AgentTaskEventType.Dispatched
                && e.LoadAttempt == attempt && e.LoadSessionId == input.AttemptId, ct)) return attempt;
        }
        throw new ForbiddenException("Unproved timing attempt.");
    }

    // Optimistic per-task writes. Only first insertion needs a population lock. A retry owns a
    // fresh context so the observer can never flush or discard the dispatcher's tracked entities.
    internal async Task<string> MergeAsync(TimingOwner owner, TaskTimingBatch input, CancellationToken ct)
    {
        for (var attempt = 1; attempt <= Attempts; attempt++)
        {
            await using var db = new AppDbContext(options);
            await using var transaction = await db.Database.BeginTransactionAsync(ct);
            var table = db.TaskTimingSummaries;
            var row = await table.SingleOrDefaultAsync(s => s.TaskId == owner.Id, ct);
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
                if (batches.FirstOrDefault(b => b.SameKey(input)) is { } prior)
                {
                    if (prior.Digest == input.Digest) return "replay";
                    throw new ConflictException("A different timing batch already finished.", "timing_conflict");
                }
                var payload = JsonSerializer.SerializeToUtf8Bytes(batches.Append(input), TaskPhase.Json);
                if (payload.Length > TaskPhase.MaxBytes)
                    row.Truncated = true;
                else
                    row.Payload = System.Text.Encoding.UTF8.GetString(payload);
                row.UpdatedAt = Now;
                row.CompletedAt = owner.CompletedAt;
                row.Revision++;
                await db.SaveChangesAsync(ct);
                if (BeforeCommit != null) await BeforeCommit(ct);
                await transaction.CommitAsync(ct);
                return payload.Length > TaskPhase.MaxBytes ? "truncated" : "stored";
            }
            catch (DbUpdateConcurrencyException) { }
        }
        throw new ConflictException("Timing summary write contention.", "timing_contention");
    }

    private async Task MakeSpaceAsync(AppDbContext db, CancellationToken ct)
    {
        var count = await db.TaskTimingSummaries.CountAsync(ct);
        var cutoff = Now.AddDays(-RetentionDays);
        var victims = await db.TaskTimingSummaries
            .Where(s => s.CompletedAt != null && (s.CompletedAt <= cutoff || count >= Capacity)
                && !db.AgentTasks.Any(t => t.Id == s.TaskId && (int)t.Status <= (int)AgentTaskStatus.Blocked))
            .OrderBy(s => s.CompletedAt).Take(32).ToListAsync(ct);
        if (count >= Capacity && victims.Count == 0)
            throw new ServiceUnavailableException("Timing capacity reached.", "timing_full");
        db.TaskTimingSummaries.RemoveRange(victims.Where((s, i) => s.CompletedAt <= cutoff || i < count - Capacity + 1));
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
            var prefix = key.ToLowerInvariant();
            var ids = await tasks.Select(t => t.Id).Union(summaries.Select(s => s.TaskId))
                .Where(i => i.ToString().Replace("-", "").StartsWith(prefix)).Take(2).ToListAsync(ct);
            if (ids.Count > 1) throw new ConflictException("Ambiguous task ID.");
            id = ids.SingleOrDefault();
        }
        var row = await summaries.SingleOrDefaultAsync(t => t.TaskId == id, ct);
        var owner = await tasks.Where(t => t.Id == id).Select(t => new { t.CreatedAt, t.CompletedAt, t.ProjectId, t.Status }).SingleOrDefaultAsync(ct);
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
        var coverage = expired ? "expired" : row?.Truncated == true || facts.Any(e => e.Outcome == "truncated") ? "truncated"
            : !batches.Any() ? "missing"
            : facts.Any(e => e.Outcome == "partial" || e.EndedAt == null) ? "partial" : "observed";
        return new
        {
            version = 1, taskId = id, projectId = owner?.ProjectId ?? row?.ProjectId, startedAt = start, endedAt = end,
            outcome = owner?.Status.ToString() ?? "unknown", coverage,
            delivery = facts.Any(e => e.Phase == "caller-delivery") ? "confirmed" : "unknown",
            checkpoint = batches.Any(b => b.Origin != "server") ? "observed" : "missing",
            view.Wall, view.Phases, view.Events,
            ageSeconds = view.AgeSeconds ?? (end == null && now.UtcDateTime >= start ? (now.UtcDateTime - start).TotalSeconds : (double?)null),
            provenance = batches.Select(b => new { b.Digest, b.Origin }),
            runs = batches.Where(b => b.Events[0].RunId != null).Select(b =>
            {
                var terminal = b.Events.Last();
                return new { terminal.RunId, terminal.Attempt, terminal.AttemptId, terminal.Outcome,
                    wall = TaskTimingProjection.Reduce(b.Events, terminal.StartedAt, terminal.EndedAt, now,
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
        bool partial = false;
        await foreach (var row in inputs.Take(Maximum).AsAsyncEnumerable().WithCancellation(ct))
        {
            count++;
            partial |= row.Truncated;
            foreach (var phase in TaskTimingBatch.Decode(row.Payload).SelectMany(b => b.Events))
            {
                if (phase.StartedAt < since || phase.DurationSeconds is not double cost || phase.Phase == "terminal") continue;
                totals[phase.Phase] = totals.GetValueOrDefault(phase.Phase) + cost;
            }
        }
        var items = totals.OrderByDescending(p => p.Value).ThenBy(p => p.Key, StringComparer.Ordinal).Skip(offset).Take(limit)
            .Select(p => new { phase = p.Key, seconds = p.Value });
        return new { version = 1, since, projectId, count, coverage = partial ? "truncated" : "observed", items,
            next = (int?)(offset < totals.Count - limit ? offset + limit : null) };
    }
}
