using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Microsoft.EntityFrameworkCore;

namespace Antiphon.Server.Infrastructure.Data;

public sealed class LandNotificationStore(AppDbContext db) : ILandNotificationStore
{
    /// <summary>
    /// One fresh tracked read. A context that does not already track the note (the hosted scan's
    /// per-note scope) uses the compiled query. A caller that already tracks it keeps that instance:
    /// reloading it is the single fresh read, so a stale concurrency token is not written back.
    /// </summary>
    public async Task<AgentTaskLandNotification> LoadNoteAsync(Guid id, CancellationToken ct)
    {
        var tracked = db.AgentTaskLandNotifications.Local.FirstOrDefault(n => n.Id == id);
        if (tracked is not null)
        {
            await db.Entry(tracked).ReloadAsync(ct);
            return tracked;
        }

        return await LandNotificationReconcileQueries.NoteById(db, id, ct);
    }

    public async Task<ReceiptPrompt?> FindReceiptAsync(Guid session, AgentTaskLandNotification note, SessionQueuedMessage row,
        string expected, int tolerance, CancellationToken ct)
    {
        var prompts = LandNoteReceipt.Prompts(db.TranscriptEntries.AsNoTracking(), session, note.IsLegacy, note.Kind,
            row.LastDeliveryBaselineSequence, row.LastDeliveryStartedAt, tolerance);
        return prompts is null ? null : await LandNoteReceipt.FirstReceiptAsync(prompts, expected, ct);
    }

    public Task<LandSessionScan?> SessionScanByIdAsync(Guid id, CancellationToken ct) =>
        LandNotificationReconcileQueries.SessionScanById(db, id, ct);

    public Task<SessionStatus> SessionStatusByIdAsync(Guid id, CancellationToken ct) =>
        LandNotificationReconcileQueries.SessionStatusById(db, id, ct);

    public Task<DateTime> SessionStartedAtByIdAsync(Guid id, CancellationToken ct) =>
        LandNotificationReconcileQueries.SessionStartedAtById(db, id, ct);

    public Task<DateTime?> SessionStartedAtOrDefaultByIdAsync(Guid id, CancellationToken ct) =>
        LandNotificationReconcileQueries.SessionStartedAtOrDefaultById(db, id, ct);

    public Task<AgentSession?> SessionFolderByIdAsync(Guid id, CancellationToken ct) =>
        LandNotificationReconcileQueries.SessionFolderById(db, id, ct);

    public Task<Guid> RootTaskIdByIdAsync(Guid id, CancellationToken ct) =>
        LandNotificationReconcileQueries.RootTaskIdById(db, id, ct);

    public Task<SessionQueuedMessage?> MessageBySourceNotificationAsync(Guid id, CancellationToken ct) =>
        LandNotificationReconcileQueries.MessageBySourceNotification(db, id, ct);

    public Task<SessionQueuedMessage> MessageByIdAsync(Guid id, CancellationToken ct) =>
        LandNotificationReconcileQueries.MessageById(db, id, ct);

    public Task<SessionQueuedMessage?> MessageOrDefaultByIdAsync(Guid id, CancellationToken ct) =>
        LandNotificationReconcileQueries.MessageOrDefaultById(db, id, ct);

    public Task StampCompletionAsync(Guid taskId, string digest, DateTime at, CancellationToken ct) =>
        StampCompletionAsync(db, taskId, digest, at, ct);

    internal static Task StampCompletionAsync(AppDbContext db, Guid taskId, string? digest, DateTime queuedAt, CancellationToken ct) =>
        db.AgentTasks.Where(t => t.Id == taskId && (t.CompletionNoteQueuedAt == null
                || t.CompletionNoteQueuedAt < t.CompletedAt && queuedAt >= t.CompletedAt))
            .ExecuteUpdateAsync(s => s
                .SetProperty(t => t.CompletionNoteQueuedAt, queuedAt)
                .SetProperty(t => t.CompletionNoteDigest, digest), ct);

    public Task<AgentTaskStatus?> TaskStatusAsync(Guid taskId, CancellationToken ct) =>
        db.AgentTasks.AsNoTracking().Where(t => t.Id == taskId)
            .Select(t => (AgentTaskStatus?)t.Status).SingleOrDefaultAsync(ct);

    public Task<bool?> RequestPendingAsync(Guid requestId, CancellationToken ct) =>
        db.AgentTaskLandRequests.AsNoTracking().Where(r => r.Id == requestId)
            .Select(r => (bool?)r.IsPending).SingleOrDefaultAsync(ct);
}
