using Antiphon.Server.Application.Interfaces;
using Antiphon.SessionRunner.Contracts;
using Microsoft.EntityFrameworkCore;

namespace Antiphon.Server.Infrastructure.Data;

public sealed class DelegateBindRefusalRecoveryStore(AppDbContext db) : IDelegateBindRefusalRecoveryStore
{
    public Task<List<string>> ListAssistantTextsContainingAsync(Guid sessionId, DateTime? dispatchedAt, string token,
        CancellationToken ct) =>
        db.TranscriptEntries.AsNoTracking()
            .Where(t => t.AgentSessionId == sessionId
                && t.Kind == TranscriptKinds.AssistantText
                && t.IsApiError != true
                && (dispatchedAt == null || t.Timestamp == null || t.Timestamp > dispatchedAt)
                && t.Text != null && t.Text.Contains(token))
            .OrderByDescending(t => t.Sequence)
            .Select(t => t.Text!)
            .Take(IDelegateBindRefusalRecoveryStore.HeldReportScanLimit)
            .ToListAsync(ct);
}
