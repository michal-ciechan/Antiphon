using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Microsoft.EntityFrameworkCore;

namespace Antiphon.Server.Infrastructure.Data;

internal sealed class StandingBootWarningStore(
    AppDbContext db,
    Func<AppDbContext, AgentSession, DateTime, CancellationToken, Task<(long PromptSequence, DateTime PromptAt)?>> readBootPrompt) : IStandingBootWarningStore
{
    public IUnitOfWork UnitOfWork { get; } = new EfUnitOfWork(db);

    public Task<AgentSession?> TryLockSessionAsync(Guid sessionId, CancellationToken ct) =>
        db.AgentSessions
            .FromSqlInterpolated($"SELECT * FROM \"AgentSessions\" WHERE \"Id\" = {sessionId} FOR UPDATE SKIP LOCKED")
            .AsNoTracking()
            .SingleOrDefaultAsync(ct);

    public Task<IReadOnlyList<StandingBootOwner>> ReadOwnersAsync(Guid sessionId, CancellationToken ct) =>
        ReadOwnersAsync(db, sessionId, ct);

    public Task<StandingBootTaskOwner> ReadTaskOwnerAsync(Guid sessionId, CancellationToken ct) =>
        ReadTaskOwnerAsync(db, sessionId, ct);

    private static readonly AgentTaskStatus[] OpenTaskStatuses =
        [AgentTaskStatus.Queued, AgentTaskStatus.Dispatched, AgentTaskStatus.Working, AgentTaskStatus.Blocked];

    /// <summary>The agent rows whose persistent pointer names this session. One read.</summary>
    internal static async Task<IReadOnlyList<StandingBootOwner>> ReadOwnersAsync(
        AppDbContext db, Guid sessionId, CancellationToken ct)
    {
        var id = sessionId.ToString("D");
        return await db.Agents.AsNoTracking()
            .Where(a => a.PersistentSessionId == id)
            .Select(a => new StandingBootOwner(a.Id, a.AlwaysOn))
            .ToListAsync(ct);
    }

    /// <summary>
    /// The open task owning this session, strongest first: an active (Working, Dispatched) owner
    /// before a waiting (Blocked, Queued) one. One read. Terminal history is not an owner.
    /// </summary>
    internal static async Task<StandingBootTaskOwner> ReadTaskOwnerAsync(
        AppDbContext db, Guid sessionId, CancellationToken ct)
    {
        var statuses = await db.AgentTasks.AsNoTracking()
            .Where(t => t.AgentSessionId == sessionId && OpenTaskStatuses.Contains(t.Status))
            .Select(t => t.Status)
            .Distinct()
            .ToListAsync(ct);
        if (statuses.Count == 0)
            return StandingBootTaskOwner.None;
        if (statuses.Contains(AgentTaskStatus.Working))
            return StandingBootTaskOwner.Working;
        if (statuses.Contains(AgentTaskStatus.Dispatched))
            return StandingBootTaskOwner.Dispatched;
        return statuses.Contains(AgentTaskStatus.Blocked) ? StandingBootTaskOwner.Blocked : StandingBootTaskOwner.Queued;
    }

    public Task<List<string?>> ReadWarningKeysAsync(Guid sessionId, string keyPrefix, CancellationToken ct) =>
        db.AgentIncidents.AsNoTracking()
            .Where(i => i.SessionId == sessionId
                && i.Kind == AgentIncidentKind.LivenessProbeFailed
                && i.FailureReason != null
                && i.FailureReason.StartsWith(keyPrefix))
            .Select(i => i.FailureReason)
            .ToListAsync(ct);

    public Task<(long PromptSequence, DateTime PromptAt)?> ReadBootPromptAsync(
        AgentSession session, DateTime launchClock, CancellationToken ct) =>
        readBootPrompt(db, session, launchClock, ct);

    public void AddWarning(AgentIncident warning) => db.AgentIncidents.Add(warning);
    public ValueTask DisposeAsync() => db.DisposeAsync();
}
