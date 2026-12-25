using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Microsoft.EntityFrameworkCore;

namespace Antiphon.Server.Infrastructure.Data;

public sealed class ChannelOutboundTerminalTranscriptStore(AppDbContext db) : IChannelOutboundTerminalTranscriptStore
{
    public Task<AgentSession?> FindSessionAsync(Guid sessionId, CancellationToken ct) =>
        db.AgentSessions.AsNoTracking().SingleOrDefaultAsync(s => s.Id == sessionId, ct);

    public Task<List<TranscriptEntry>> ListStoredEntriesAsync(Guid sessionId, string[] uuids, long[] sequences,
        CancellationToken ct) =>
        db.TranscriptEntries.AsNoTracking().Where(t => t.AgentSessionId == sessionId
            && (t.Uuid != null && uuids.Contains(t.Uuid) || sequences.Contains(t.Sequence))).ToListAsync(ct);

    public Task<bool> IsStillTerminalAsync(Guid sessionId, DateTime startedAt, CancellationToken ct) =>
        db.AgentSessions.AnyAsync(s => s.Id == sessionId && s.StartedAt == startedAt
            && (s.Status == SessionStatus.Stopped || s.Status == SessionStatus.Failed), ct);
}
