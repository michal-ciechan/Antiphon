using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Microsoft.EntityFrameworkCore;

namespace Antiphon.Server.Infrastructure.Data;

public class TaskParkPublicationStore(AppDbContext db)
{
    protected AppDbContext Context => db;

    public bool HasPendingChanges => db.ChangeTracker.HasChanges();

    public Task<AgentTaskPark?> ReadParkAsync(Guid id, CancellationToken ct) =>
        db.AgentTaskParks.AsNoTracking().SingleOrDefaultAsync(p => p.Id == id, ct);

    public Task<AgentTask?> ReadTaskAsync(Guid id, CancellationToken ct) =>
        db.AgentTasks.AsNoTracking().SingleOrDefaultAsync(t => t.Id == id, ct);

    public Task<AgentSession?> ReadSessionAsync(Guid? id, CancellationToken ct) =>
        db.AgentSessions.AsNoTracking().SingleOrDefaultAsync(s => s.Id == id, ct);

    public Task<Guid> ReadLatestBlockAsync(Guid taskId, CancellationToken ct) =>
        db.AgentTaskEvents.AsNoTracking().Where(e => e.AgentTaskId == taskId && e.Type == AgentTaskEventType.Blocked)
            .OrderByDescending(e => e.At).ThenByDescending(e => e.Id).Select(e => e.Id).FirstOrDefaultAsync(ct);

    public Task<List<AgentTask>> ReadOtherActiveTasksAsync(Guid taskId, CancellationToken ct) =>
        db.AgentTasks.AsNoTracking().Where(t => t.Id != taskId
            && t.Status != AgentTaskStatus.Succeeded && t.Status != AgentTaskStatus.Failed && t.Status != AgentTaskStatus.Canceled)
            .ToListAsync(ct);

    public Task<List<AgentSession>> ReadOtherActiveSessionsAsync(Guid? sessionId, CancellationToken ct) =>
        db.AgentSessions.AsNoTracking().Where(s => s.Id != sessionId
            && s.Status != SessionStatus.Stopped && s.Status != SessionStatus.Failed).ToListAsync(ct);

    public Task<bool> HasHandoffAsync(Guid taskId, Guid blockId, Guid parentId, string digest, CancellationToken ct) =>
        db.AgentTaskLandNotifications.AnyAsync(n => n.TaskId == taskId
            && n.SourceEventId == blockId && n.Kind == LandNotificationKind.TaskCompletion
            && n.ParentSessionId == parentId && n.ContentDigest == digest, ct);

    public Task<int> RequestAsync(Guid id, long revision, string identity, string endpoint, DateTime now, CancellationToken ct) =>
        db.AgentTaskParks.Where(p => p.Id == id && p.Revision == revision)
            .ExecuteUpdateAsync(s => s.SetProperty(p => p.RepositoryIdentity, identity)
                .SetProperty(p => p.EndpointFingerprint, endpoint)
                .SetProperty(p => p.State, AgentTaskParkState.Requested)
                .SetProperty(p => p.HeldFromState, (AgentTaskParkState?)null)
                .SetProperty(p => p.ReasonCode, "park_publication_requested")
                .SetProperty(p => p.NextAttemptAt, (DateTime?)null)
                .SetProperty(p => p.UpdatedAt, now)
                .SetProperty(p => p.Revision, p => p.Revision + 1), ct);

    public Task<int> PublishAsync(Guid parkId, long revision, TaskParkPublicationEvidence evidence, string digest,
        bool syncRequired, string reason, DateTime now, CancellationToken ct) =>
        db.AgentTaskParks.Where(p => p.Id == parkId && p.Revision == revision
                && p.State == AgentTaskParkState.Requested && p.PublicationReceiptId == null)
            .ExecuteUpdateAsync(s => s.SetProperty(p => p.PublicationReceiptId, evidence.ReceiptId)
                .SetProperty(p => p.PublicationReceiptDigest, digest)
                .SetProperty(p => p.SourceSha, evidence.SourceSha).SetProperty(p => p.VerifiedRemoteSha, evidence.RemoteSha)
                .SetProperty(p => p.SyncState, syncRequired ? AgentTaskParkSyncState.Pending : AgentTaskParkSyncState.NotRequired)
                .SetProperty(p => p.SyncSourceSha, syncRequired ? evidence.SourceSha : null)
                .SetProperty(p => p.SyncReasonCode, syncRequired ? "park_sync_pending" : null)
                .SetProperty(p => p.SyncNextAttemptAt, syncRequired ? now : (DateTime?)null)
                .SetProperty(p => p.State, AgentTaskParkState.Published).SetProperty(p => p.ReasonCode, reason)
                .SetProperty(p => p.PublishedAt, now).SetProperty(p => p.UpdatedAt, now)
                .SetProperty(p => p.Revision, p => p.Revision + 1), ct);
}
