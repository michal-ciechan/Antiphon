using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Entities;
using Antiphon.SessionRunner.Contracts;
using Microsoft.EntityFrameworkCore;

namespace Antiphon.Server.Infrastructure.Data;

public sealed class RemoteSpillCourierStore(AppDbContext db) : IRemoteSpillCourierStore
{
    public Task<SessionQueuedMessage?> FindQueuedMessageAsync(Guid messageId, Guid sessionId, CancellationToken ct) =>
        db.SessionQueuedMessages
            .Where(m => m.Id == messageId && m.AgentSessionId == sessionId)
            .SingleOrDefaultAsync(ct);

    public Task<List<SessionQueuedMessage>> ListQueuedMessagesAsync(Guid[] messageIds, CancellationToken ct) =>
        db.SessionQueuedMessages.Where(m => messageIds.Contains(m.Id)).ToListAsync(ct);

    public Task<string?> ReadRunnerCwdAsync(Guid sessionId, CancellationToken ct) =>
        db.AgentSessions.AsNoTracking().Where(s => s.Id == sessionId)
            .Select(s => s.RunnerCwd).SingleOrDefaultAsync(ct);

    public Task<List<string>> ListUserPromptTextsAsync(Guid sessionId, CancellationToken ct) =>
        db.TranscriptEntries.AsNoTracking()
            .Where(t => t.AgentSessionId == sessionId
                && t.Kind == TranscriptKinds.UserPrompt
                && t.Text != null)
            .Select(t => t.Text!)
            .ToListAsync(ct);

    public Task<string?> ReadCompletionDeliveryJsonAsync(Guid? notificationId, CancellationToken ct) =>
        db.AgentTaskLandNotifications.AsNoTracking()
            .Where(n => n.Id == notificationId)
            .Select(n => n.CompletionDeliveryJson)
            .FirstOrDefaultAsync(ct);

    public Task<List<SpillMemberSource>> ListMemberSourcesAsync(IReadOnlyList<Guid> messageIds, CancellationToken ct) =>
        db.SessionQueuedMessages.AsNoTracking()
            .Where(m => messageIds.Contains(m.Id))
            .Select(m => new SpillMemberSource(m.Id, m.SourceLandNotificationId))
            .ToListAsync(ct);

    public Task<List<SpillNoteDelivery>> ListCompletionDeliveriesAsync(List<Guid> notificationIds, CancellationToken ct) =>
        db.AgentTaskLandNotifications.AsNoTracking()
            .Where(n => notificationIds.Contains(n.Id))
            .Select(n => new SpillNoteDelivery(n.Id, n.CompletionDeliveryJson))
            .ToListAsync(ct);
}
