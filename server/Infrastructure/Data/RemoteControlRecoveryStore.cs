using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Microsoft.EntityFrameworkCore;

namespace Antiphon.Server.Infrastructure.Data;

public sealed class RemoteControlRecoveryStore(AppDbContext db) : IRemoteControlRecoveryStore
{
    public Task<bool> HasOpenEpisodeAsync(Guid sessionId, DateTime normalizedGeneration, CancellationToken ct) =>
        db.RemoteControlModalEpisodes.AsNoTracking().AnyAsync(
            e => e.SessionId == sessionId
                && e.AcceptedStartedAt == normalizedGeneration
                && e.ResolvedAt == null, ct);

    public Task<List<RemoteControlModalEpisode>> ListOpenEpisodesAsync(
        Guid sessionId, DateTime normalizedGeneration, CancellationToken ct) =>
        db.RemoteControlModalEpisodes
            .Where(e => e.SessionId == sessionId && e.AcceptedStartedAt == normalizedGeneration && e.ResolvedAt == null)
            .ToListAsync(ct);

    public Task<RemoteControlModalEpisode?> FindOpenEpisodeAsync(
        Guid sessionId, DateTime normalizedGeneration, CancellationToken ct) =>
        db.RemoteControlModalEpisodes
            .FirstOrDefaultAsync(e => e.SessionId == sessionId && e.AcceptedStartedAt == normalizedGeneration && e.ResolvedAt == null, ct);

    public Task<RemoteControlModalEpisode?> FindEpisodeAsync(Guid episodeId, CancellationToken ct) =>
        db.RemoteControlModalEpisodes.FirstOrDefaultAsync(e => e.Id == episodeId, ct);

    public async Task<bool> TryAddEpisodeAsync(RemoteControlModalEpisode episode, CancellationToken ct)
    {
        db.RemoteControlModalEpisodes.Add(episode);
        try
        {
            await db.SaveChangesAsync(ct);
            return true;
        }
        catch (DbUpdateException)
        {
            return false;
        }
    }

    public Task<List<SessionQueuedMessage>> ListUnclassifiedOpenMessagesAsync(CancellationToken ct) =>
        db.SessionQueuedMessages
            .Where(m => m.MaintenanceKind == RemoteControlMaintenanceKind.None
                && (m.Status == QueuedMessageStatus.Pending || m.Status == QueuedMessageStatus.Sent)
                && m.DeliveryVerdict == null)
            .ToListAsync(ct);

    public Task<bool> HasUnconfirmedArmAsync(Guid sessionId, DateTime normalizedGeneration, CancellationToken ct) =>
        db.SessionQueuedMessages.AnyAsync(
            m => m.AgentSessionId == sessionId
                && m.MaintenanceAcceptedStartedAt == normalizedGeneration
                && m.MaintenanceResult == RemoteControlArmResult.ArmUnconfirmed, ct);

    public Task<SessionQueuedMessage?> FindActiveSlotAsync(Guid sessionId, CancellationToken ct) =>
        db.SessionQueuedMessages
            .Where(m => m.AgentSessionId == sessionId && m.MaintenanceSlotActive)
            .OrderBy(m => m.Sequence)
            .FirstOrDefaultAsync(ct);

    public Task<Guid> FindActiveSlotIdAsync(Guid sessionId, CancellationToken ct) =>
        db.SessionQueuedMessages.AsNoTracking()
            .Where(m => m.AgentSessionId == sessionId && m.MaintenanceSlotActive)
            .Select(m => m.Id)
            .FirstOrDefaultAsync(ct);

    public Task<long?> ReadMaxQueueSequenceAsync(Guid sessionId, CancellationToken ct) =>
        db.SessionQueuedMessages
            .Where(m => m.AgentSessionId == sessionId)
            .Select(m => (long?)m.Sequence)
            .MaxAsync(ct);

    public async Task<bool> TryAddReservationAsync(SessionQueuedMessage row, CancellationToken ct)
    {
        db.SessionQueuedMessages.Add(row);
        try
        {
            await db.SaveChangesAsync(ct);
            return true;
        }
        catch (DbUpdateException)
        {
            return false;
        }
    }

    public Task<SessionQueuedMessage?> FindQueuedMessageAsync(Guid messageId, CancellationToken ct) =>
        db.SessionQueuedMessages.FirstOrDefaultAsync(m => m.Id == messageId, ct);

    public Task<AgentSession?> ReadSessionAsync(Guid sessionId, CancellationToken ct) =>
        db.AgentSessions.AsNoTracking().FirstOrDefaultAsync(s => s.Id == sessionId, ct);

    public async Task<bool> IsWorkingAsync(Guid sessionId, string caller, CancellationToken ct) =>
        (await TranscriptWorkingStateQuery.ReadAsync(db, [sessionId], ct, caller))[sessionId];

    public Task<Guid?> FindPersistentAgentIdAsync(Guid sessionId, CancellationToken ct) =>
        db.Agents.AsNoTracking()
            .Where(a => a.PersistentSessionId == sessionId.ToString("D"))
            .Select(a => (Guid?)a.Id)
            .FirstOrDefaultAsync(ct);

    public async Task<bool> IsChannelBoundAsync(Guid sessionId, CancellationToken ct)
    {
        var agentId = await db.Agents.AsNoTracking()
            .Where(a => a.PersistentSessionId == sessionId.ToString("D"))
            .Select(a => (Guid?)a.Id)
            .FirstOrDefaultAsync(ct);
        if (agentId is not Guid id)
            return false;
        return await db.ChatChannels.AsNoTracking().AnyAsync(ch => ch.AgentId == id, ct);
    }

    public void AddIncident(AgentIncident incident) => db.AgentIncidents.Add(incident);
}
