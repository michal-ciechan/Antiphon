using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Microsoft.EntityFrameworkCore;

namespace Antiphon.Server.Infrastructure.Data;

public sealed class AlertStore(AppDbContext db) : IAlertStore
{
    public Task<bool> ExistsAsync(Guid id, CancellationToken ct) =>
        db.Alerts.AsNoTracking().AnyAsync(alert => alert.Id == id, ct);

    public Task<bool> IsQueuedRevisionAsync(Guid taskId, Guid revision, CancellationToken ct) =>
        db.AgentTasks.AnyAsync(t => t.Id == taskId && t.Status == AgentTaskStatus.Queued
            && t.ConcurrencyToken == revision, ct);

    public void Add(Alert alert) => db.Alerts.Add(alert);

    public void Detach(Alert alert) => db.Entry(alert).State = EntityState.Detached;

    public Task<int> TryAdvanceAdmissionAsync(AdmissionQueueEntry entry, CancellationToken ct) =>
        db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO "AgentTaskAdmissionAlerts" AS marker ("TaskId", "Kind", "EntryId", "EnteredAt", "Attempt")
            SELECT "Id", {entry.Kind}, {entry.Id}, {entry.EnteredAt}, {entry.Attempt}
            FROM "AgentTasks"
            WHERE "Id" = {entry.TaskId} AND "Status" = {(int)AgentTaskStatus.Queued}
                AND "ConcurrencyToken" = {entry.Revision}
            ON CONFLICT ("TaskId", "Kind") DO UPDATE SET
                "EntryId" = EXCLUDED."EntryId", "EnteredAt" = EXCLUDED."EnteredAt", "Attempt" = EXCLUDED."Attempt"
            WHERE (marker."Attempt", marker."EnteredAt", marker."EntryId")
                < (EXCLUDED."Attempt", EXCLUDED."EnteredAt", EXCLUDED."EntryId")
            """, ct);
}
