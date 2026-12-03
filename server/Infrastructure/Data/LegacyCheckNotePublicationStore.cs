using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Application.Interfaces;
using Microsoft.EntityFrameworkCore;

namespace Antiphon.Server.Infrastructure.Data;

public sealed class LegacyCheckNotePublicationStore(AppDbContext db) : ILegacyCheckNotePublicationStore
{
    public Task<AgentTask?> FindTaskAsync(Guid id, CancellationToken ct) =>
        db.AgentTasks.AsNoTracking().FirstOrDefaultAsync(t => t.Id == id, ct);

    public Task<AgentSession?> FindSessionAsync(Guid id, CancellationToken ct) =>
        db.AgentSessions.AsNoTracking().FirstOrDefaultAsync(s => s.Id == id, ct);

    public Task<CheckCompactionRecovery?> FindAwaitingRecoveryAsync(
        Guid recoveryId, Guid seat, Guid interpreterSession, DateTime generation, CancellationToken ct) =>
        db.CheckCompactionRecoveries.FirstOrDefaultAsync(r =>
            r.Id == recoveryId
            && r.State == CheckCompactionRecoveryState.AwaitingCheck
            && r.PhysicalAgentId == seat
            && r.ResumeSessionId == interpreterSession
            && r.ResumeAcceptedStartedAt == generation, ct);

    public Task<LegacyCheckNotePublication?> FindExecutionAsync(
        Guid checkedTaskId, int attempt, DateTime dispatchedAt, int checkNumber, CancellationToken ct) =>
        db.LegacyCheckNotePublications.FirstOrDefaultAsync(p =>
            p.CheckedTaskId == checkedTaskId
            && p.CheckedTaskAttempt == attempt
            && p.CheckedTaskDispatchedAt == dispatchedAt
            && p.CheckNumber == checkNumber, ct);

    public Task<LegacyCheckNotePublication> GetPublicationAsync(Guid id, CancellationToken ct) =>
        db.LegacyCheckNotePublications.FirstAsync(p => p.Id == id, ct);

    public Task<LegacyCheckNotePublication> GetPublicationSnapshotAsync(Guid id, CancellationToken ct) =>
        db.LegacyCheckNotePublications.AsNoTracking().FirstAsync(p => p.Id == id, ct);

    public Task<LegacyCheckNotePublication?> FindPublicationAsync(Guid id, CancellationToken ct) =>
        db.LegacyCheckNotePublications.FirstOrDefaultAsync(p => p.Id == id, ct);

    public Task<bool> TaskExistsAsync(Guid id, CancellationToken ct) => db.AgentTasks.AnyAsync(t => t.Id == id, ct);

    public Task ReloadTaskAsync(AgentTask task, CancellationToken ct) => db.Entry(task).ReloadAsync(ct);

    public Task ReloadPublicationAsync(LegacyCheckNotePublication publication, CancellationToken ct) =>
        db.Entry(publication).ReloadAsync(ct);

    public void AddPublication(LegacyCheckNotePublication publication) => db.LegacyCheckNotePublications.Add(publication);

    public void AddEvent(AgentTaskEvent taskEvent) => db.AgentTaskEvents.Add(taskEvent);

    public void AddTask(AgentTask task) => db.AgentTasks.Add(task);

    public void AddNotification(AgentTaskLandNotification notification) => db.AgentTaskLandNotifications.Add(notification);

    public async Task<bool> TrySaveSelectionAsync(CancellationToken ct)
    {
        try
        {
            await db.SaveChangesAsync(ct);
            return true;
        }
        catch (DbUpdateConcurrencyException)
        {
            return false;
        }
    }
}
