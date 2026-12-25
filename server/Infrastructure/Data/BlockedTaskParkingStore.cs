using System.Text.Json;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Microsoft.EntityFrameworkCore;

namespace Antiphon.Server.Infrastructure.Data;

public sealed class BlockedTaskParkingStore(AppDbContext db) : IBlockedTaskParkingStore
{
    public bool HasPendingChanges => db.ChangeTracker.HasChanges();

    public Task<AgentTask?> ReadTaskAsync(Guid id, CancellationToken ct) =>
        db.AgentTasks.AsNoTracking().SingleOrDefaultAsync(t => t.Id == id, ct);

    public Task<AgentTaskPark?> ReadParkAsync(Guid id, CancellationToken ct) =>
        db.AgentTaskParks.AsNoTracking().SingleOrDefaultAsync(p => p.Id == id, ct);

    public Task<AgentTaskPark?> ReadEpisodeAsync(Guid taskId, int attempt, Guid blockEventId, CancellationToken ct) =>
        db.AgentTaskParks.AsNoTracking().SingleOrDefaultAsync(p =>
            p.TaskId == taskId && p.Attempt == attempt && p.BlockEventId == blockEventId, ct);

    public Task<AgentSession?> ReadSessionAsync(Guid? id, CancellationToken ct) =>
        db.AgentSessions.AsNoTracking().SingleOrDefaultAsync(s => s.Id == id, ct);

    public Task<long?> ReadTranscriptFloorAsync(Guid sessionId, CancellationToken ct) =>
        db.TranscriptEntries.AsNoTracking().Where(t => t.AgentSessionId == sessionId).MaxAsync(t => (long?)t.Sequence, ct);

    public Task<int> TransitionAsync(Guid parkId, long revision, AgentTaskParkState expected, AgentTaskParkState next,
        string reasonCode, DateTime now, DateTime? due, CancellationToken ct) =>
        db.AgentTaskParks.Where(p => p.Id == parkId && p.Revision == revision && p.State == expected)
            .ExecuteUpdateAsync(s => s.SetProperty(p => p.State, next)
                .SetProperty(p => p.HeldFromState, next == AgentTaskParkState.Held ? expected : (AgentTaskParkState?)null)
                .SetProperty(p => p.ReasonCode, reasonCode).SetProperty(p => p.Revision, p => p.Revision + 1)
                .SetProperty(p => p.UpdatedAt, now)
                .SetProperty(p => p.NextAttemptAt, due)
                .SetProperty(p => p.PublishedAt, p => next == AgentTaskParkState.Published ? now : p.PublishedAt)
                .SetProperty(p => p.ReleasePendingAt, p => next == AgentTaskParkState.ReleasePending ? now : p.ReleasePendingAt)
                .SetProperty(p => p.ParkedAt, p => next == AgentTaskParkState.Parked ? now : p.ParkedAt)
                .SetProperty(p => p.ResumePendingAt, p => next == AgentTaskParkState.ResumePending ? now : p.ResumePendingAt)
                .SetProperty(p => p.ResumedAt, p => next == AgentTaskParkState.Resumed ? now : p.ResumedAt), ct);

    public void AddPark(AgentTaskPark park) => db.AgentTaskParks.Add(park);

    public Task StampHeldAttemptAsync(Guid parkId, long revision, DateTime? nextAttemptAt, string reasonCode,
        DateTime now, CancellationToken ct) =>
        db.AgentTaskParks.Where(p => p.Id == parkId && p.Revision == revision && p.State == AgentTaskParkState.Held)
            .ExecuteUpdateAsync(s => s.SetProperty(p => p.NextAttemptAt, nextAttemptAt)
                .SetProperty(p => p.ReasonCode, reasonCode)
                .SetProperty(p => p.UpdatedAt, now), ct);

    public Task<int> StampDueHeldAttemptAsync(Guid parkId, long revision, DateTime? next,
        DateTime now, CancellationToken ct) =>
        db.AgentTaskParks.Where(p => p.Id == parkId && p.Revision == revision
                && p.State == AgentTaskParkState.Held && (p.NextAttemptAt == null || p.NextAttemptAt <= now))
            .ExecuteUpdateAsync(s => s.SetProperty(p => p.NextAttemptAt, next)
                .SetProperty(p => p.ReasonCode, IBlockedTaskParkingStore.UnloadedEpisodeReason)
                .SetProperty(p => p.UpdatedAt, now), ct);

    public Task<int> UpdateCursorAsync(Guid taskId, DateTime now, CancellationToken ct) =>
        db.BlockedTaskParkReclaimCursors.Where(c => c.Id == 1)
            .ExecuteUpdateAsync(s => s.SetProperty(c => c.AfterTaskId, taskId).SetProperty(c => c.UpdatedAt, now), ct);

    public void AddCursor(BlockedTaskParkReclaimCursor cursor) => db.BlockedTaskParkReclaimCursors.Add(cursor);

    public async Task<IReadOnlyList<Guid>> NextLegacyPageAsync(int pageSize, CancellationToken ct)
    {
        var after = await db.BlockedTaskParkReclaimCursors.AsNoTracking()
            .Where(c => c.Id == 1).Select(c => c.AfterTaskId).FirstOrDefaultAsync(ct) ?? Guid.Empty;
        var page = await db.AgentTasks.AsNoTracking()
            .Where(t => t.Status == AgentTaskStatus.Blocked && t.Id > after)
            .OrderBy(t => t.Id).Select(t => t.Id).Take(pageSize).ToListAsync(ct);
        if (page.Count >= pageSize || after == Guid.Empty) return page;
        var more = await db.AgentTasks.AsNoTracking()
            .Where(t => t.Status == AgentTaskStatus.Blocked && t.Id <= after)
            .OrderBy(t => t.Id).Select(t => t.Id).Take(pageSize - page.Count).ToListAsync(ct);
        page.AddRange(more);
        return page;
    }

    // A nonreport hold retains the existing transcript through a fixed coordinate. Never
    // manufacture Result/CompletedAt, and never let later ingestion change this checkpoint.
    public async Task<string?> ReadHandoffDigestAsync(AgentTask task,
        long? floor, CancellationToken ct)
    {
        if (task.Result is not null) return ParkFingerprint.Digest(task.Result);
        if (task.AgentSessionId is null || floor is null) return null;
        var entries = await db.TranscriptEntries.AsNoTracking()
            .Where(e => e.AgentSessionId == task.AgentSessionId && e.Sequence <= floor)
            .OrderBy(e => e.Sequence)
            .Select(e => new { e.Sequence, e.Kind, e.Uuid, e.Text, e.ToolName, e.ToolInput,
                e.ToolUseId, e.StopReason, e.ApiErrorClass }).ToListAsync(ct);
        return entries.Count == 0 ? null : ParkFingerprint.Digest(JsonSerializer.Serialize(entries));
    }

    public Task<AgentTaskEvent?> ReadLatestBlockAsync(Guid taskId, CancellationToken ct) =>
        db.AgentTaskEvents.AsNoTracking().Where(e => e.AgentTaskId == taskId && e.Type == AgentTaskEventType.Blocked)
            .OrderByDescending(e => e.At).ThenByDescending(e => e.Id).FirstOrDefaultAsync(ct);
}
