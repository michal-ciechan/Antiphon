using Antiphon.Server.Application.Exceptions;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace Antiphon.Server.Infrastructure.Data;

public sealed class KeepSixStore(AppDbContext db) : IKeepSixStore
{
    public Task<List<Agent>> ReadPopulationAsync(string bundle, AgentTaskRole specialistRole, CancellationToken ct) =>
        CallerWakeStore.StandingOrchestrators(db, bundle, specialistRole).ToListAsync(ct);

    public Task<Dictionary<Guid, KeepSixOrchestrator>> ReadRowsAsync(Guid[] agentIds, CancellationToken ct) =>
        db.KeepSixOrchestrators.AsNoTracking().Where(row => agentIds.Contains(row.AgentId))
            .ToDictionaryAsync(row => row.AgentId, ct);

    public Task<KeepSixOrchestrator?> FindForWriteAsync(Guid agentId, CancellationToken ct) =>
        db.KeepSixOrchestrators.SingleOrDefaultAsync(row => row.AgentId == agentId, ct);

    public void Add(KeepSixOrchestrator row) => db.KeepSixOrchestrators.Add(row);

    public async Task SaveSettingsAsync(long expectedRevision, CancellationToken ct)
    {
        try
        {
            await db.SaveChangesAsync(ct).ConfigureAwait(false);
        }
        catch (DbUpdateException ex) when (ex is DbUpdateConcurrencyException || IsUniqueViolation(ex))
        {
            throw new ConflictException(
                $"Keep-six revision is no longer {expectedRevision}.", ex, "keep_six_revision");
        }
    }

    public async Task SaveExistingAsync(CancellationToken ct)
    {
        try
        {
            await db.SaveChangesAsync(ct).ConfigureAwait(false);
        }
        catch (DbUpdateConcurrencyException ex)
        {
            throw new ConflictException("Keep-six revision changed during the write.", ex, "keep_six_revision");
        }
    }

    public Task<bool> HasTaskTokenAsync(Guid agentId, string hash, CancellationToken ct) =>
        db.AgentTasks.AsNoTracking().AnyAsync(task => task.AgentId == agentId && task.TokenHash == hash, ct);

    public Task<bool> HasStandingTokenAsync(Guid agentId, string hash, CancellationToken ct) =>
        db.AgentSessions.AsNoTracking()
            .AnyAsync(session => session.DelegationTokenHash == hash && session.StandingAgentId == agentId, ct);

    public Task<bool> HasSessionTokenAsync(Guid sessionId, string hash, CancellationToken ct) =>
        db.AgentSessions.AsNoTracking()
            .AnyAsync(session => session.DelegationTokenHash == hash && session.Id == sessionId, ct);

    public Task<List<Guid>> ReadPendingReminderIdsAsync(Guid sessionId, string header, CancellationToken ct) =>
        db.SessionQueuedMessages.AsNoTracking()
            .Where(message => message.AgentSessionId == sessionId && message.NoteHeader == header
                && message.Status == QueuedMessageStatus.Pending)
            .Select(message => message.Id).ToListAsync(ct);

    private static bool IsUniqueViolation(DbUpdateException exception)
    {
        for (Exception? current = exception; current is not null; current = current.InnerException)
        {
            if (current is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation })
                return true;
        }

        return false;
    }
}
