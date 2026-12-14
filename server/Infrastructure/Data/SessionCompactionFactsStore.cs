using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Entities;
using Microsoft.EntityFrameworkCore;

namespace Antiphon.Server.Infrastructure.Data;

/// <summary>CARD-1729 Phase 9: <see cref="ISessionCompactionFactsStore"/> over the context that saves the transcript inserts.</summary>
public sealed class SessionCompactionFactsStore(AppDbContext db) : ISessionCompactionFactsStore
{
    public IContextCompactionStore Reads => new ContextCompactionStore(db);

    public IReadOnlyList<TranscriptEntry> PendingTranscriptInserts(Guid sessionId) =>
        db.ChangeTracker.Entries<TranscriptEntry>()
            .Where(e => e.State == EntityState.Added && e.Entity.AgentSessionId == sessionId)
            .Select(e => e.Entity)
            .OrderBy(e => e.Sequence)
            .ToList();

    public Task<SessionCompactionFacts?> FindTrackedFactsAsync(Guid sessionId, CancellationToken ct) =>
        db.SessionCompactionFacts
            .FirstOrDefaultAsync(f => f.AgentSessionId == sessionId, ct);

    public void AddFacts(SessionCompactionFacts facts) => db.SessionCompactionFacts.Add(facts);
}
