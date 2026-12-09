using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;

namespace Antiphon.Server.Infrastructure.Data;

/// <summary>
/// CARD-1729 Phase 9, round (d): <see cref="IBootReplyWatchdogStore"/> over the sweep scope's context. Each query is the one
/// <c>BootReplyWatchdogService</c> ran, over values of the names it captured (<c>LiveSessionStatuses</c>, <c>session</c>,
/// <c>sequence</c>, <c>prefix</c>, <c>key</c>), with the anonymous prompt projection now a record of the same member names, so
/// its SQL is unchanged.
/// </summary>
internal sealed class BootReplyWatchdogStore(AppDbContext db) : IBootReplyWatchdogStore
{
    private static readonly SessionStatus[] LiveSessionStatuses =
        [SessionStatus.Starting, SessionStatus.Running, SessionStatus.Stopping];

    public IBootReplyStore Replies { get; } = new BootReplyStore(db);

    public ISessionOwnerLookupStore Owners { get; } = new SessionOwnerLookupStore(db);

    public ISessionContextUsageStore ContextUsage { get; } = new SessionContextUsageStore(db);

    public Task<List<AgentSession>> ListLiveAsync(CancellationToken ct) =>
        db.AgentSessions
            .Where(s => LiveSessionStatuses.Contains(s.Status))
            .ToListAsync(ct);

    public Task<IReadOnlyList<StandingBootOwner>> ReadOwnersAsync(Guid sessionId, CancellationToken ct) =>
        StandingBootWarningStore.ReadOwnersAsync(db, sessionId, ct);

    public Task<StandingBootTaskOwner> ReadTaskOwnerAsync(Guid sessionId, CancellationToken ct) =>
        StandingBootWarningStore.ReadTaskOwnerAsync(db, sessionId, ct);

    public Task<List<string?>> ReadIncidentKeysAsync(AgentSession session, string prefix, CancellationToken ct) =>
        db.AgentIncidents.AsNoTracking()
            .Where(i => i.SessionId == session.Id
                && i.Kind == AgentIncidentKind.LivenessProbeFailed
                && i.FailureReason != null
                && i.FailureReason.StartsWith(prefix))
            .Select(i => i.FailureReason)
            .ToListAsync(ct);

    public Task<List<BootReplyRow>> ReadRowsAfterAsync(AgentSession session, long sequence, CancellationToken ct) =>
        db.TranscriptEntries.AsNoTracking()
            .Where(t => t.AgentSessionId == session.Id && t.Sequence > sequence)
            .OrderBy(t => t.Sequence)
            .Select(t => new BootReplyRow(t.Sequence, t.Kind))
            .ToListAsync(ct);

    public Task<bool> IncidentExistsAsync(AgentSession session, string key, CancellationToken ct) =>
        db.AgentIncidents.AsNoTracking().AnyAsync(
            i => i.SessionId == session.Id
                && i.Kind == AgentIncidentKind.LivenessProbeFailed
                && i.FailureReason == key, ct);

    public Task<BootReplyPromptRow?> ReadPromptAsync(AgentSession session, long sequence, CancellationToken ct) =>
        db.TranscriptEntries.AsNoTracking()
            .Where(t => t.AgentSessionId == session.Id && t.Sequence == sequence)
            .Select(t => new BootReplyPromptRow { At = (DateTime?)(t.Timestamp ?? t.CreatedAt), Kind = t.Kind })
            .FirstOrDefaultAsync(ct);

    public Task<List<string>> ReadKindsAfterAsync(AgentSession session, long sequence, CancellationToken ct) =>
        db.TranscriptEntries.AsNoTracking()
            .Where(t => t.AgentSessionId == session.Id && t.Sequence > sequence)
            .OrderBy(t => t.Sequence)
            .Take(8)
            .Select(t => t.Kind + "@" + t.Sequence)
            .ToListAsync(ct);

    public void AddIncident(AgentIncident incident) => db.AgentIncidents.Add(incident);

    public IStandingBootWarningStore OpenWarningStore(BootPromptReader readBootPrompt) =>
        WarningStore(new AppDbContext((DbContextOptions<AppDbContext>)db.GetService<IDbContextOptions>()), readBootPrompt);

    /// <summary>The standing receipt writer's store over <paramref name="writerDb"/> (the CARD-1156 test seam builds its own).</summary>
    internal static IStandingBootWarningStore WarningStore(AppDbContext writerDb, BootPromptReader readBootPrompt) =>
        new StandingBootWarningStore(
            writerDb,
            (lockedDb, lockedSession, launchClock, token) => readBootPrompt(new BootReplyStore(lockedDb), lockedSession, launchClock, token));
}
