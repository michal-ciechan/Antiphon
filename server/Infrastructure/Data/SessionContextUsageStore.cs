using System.Text.RegularExpressions;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.SessionRunner.Contracts;
using Microsoft.EntityFrameworkCore;

namespace Antiphon.Server.Infrastructure.Data;

public sealed class SessionContextUsageStore(AppDbContext db) : ISessionContextUsageStore
{
    public async Task<List<TranscriptContextRow>?> LoadDiagnosticRowsAsync(
        ContextDiagnosticSession session, bool usesTurnSums, CancellationToken ct)
    {
        // Validate the bound generation in the same statement as the read. A matching session
        // with no eligible history yields an empty list. A changed or missing session yields no row.
        var observed = await db.AgentSessions.AsNoTracking().TagWith("Context fullness diagnostic")
            .Where(s => s.Id == session.Id && s.StartedAt == session.StartedAt
                && s.LaunchResumedAt == session.LaunchResumedAt && s.EndedAt == session.EndedAt
                && s.Status == session.Status && s.AgentKind == session.Provider
                && s.EffectiveModelId == session.EffectiveModelId)
            .Select(_ => new
            {
                Rows = db.TranscriptEntries.AsNoTracking()
                    .Where(t => t.AgentSessionId == session.Id && (
                        (t.InputTokens != null && (!usesTurnSums || t.ModelCalls == 1)
                            && (t.IsApiError != true
                                || (t.Kind != TranscriptKinds.AssistantText && t.Kind != TranscriptKinds.TurnEnd)))
                        || t.Kind == TranscriptKinds.CompactBoundary
                        || (t.Kind == TranscriptKinds.UserPrompt && t.Text != null
                            && Regex.IsMatch(t.Text, SessionContextQueries.ClearCommandPattern))))
                    .OrderByDescending(t => t.Sequence)
                    .Take(SessionContextQueries.DiagnosticRowLimit + 1)
                    .Select(t => new TranscriptContextRow(
                        t.Sequence, t.Kind,
                        t.Kind == TranscriptKinds.CompactBoundary || t.Kind == TranscriptKinds.UserPrompt
                            ? t.Text : null,
                        t.InputTokens, t.OutputTokens, t.CacheReadTokens, t.CacheCreationTokens,
                        t.Model, t.IsApiError, t.ModelCalls, t.Timestamp))
                    .ToList(),
            }).SingleOrDefaultAsync(ct);
        return observed?.Rows;
    }

    public async Task<List<(Guid SessionId, TranscriptContextRow Row)>> LoadFullnessRowsAsync(List<Guid> sessionIds, CancellationToken ct)
    {
        var ids = sessionIds;
        var rows = await db.TranscriptEntries
            .AsNoTracking()
            .Where(t => ids.Contains(t.AgentSessionId) && (
                t.InputTokens != null
                || t.Kind == TranscriptKinds.CompactBoundary
                || (t.Kind == TranscriptKinds.UserPrompt
                    && t.Text != null
                    && t.Text.Contains(TranscriptKinds.LocalCommandPrefix))))
            .Select(t => new
            {
                t.AgentSessionId,
                t.Sequence,
                t.Kind,
                t.Text,
                t.InputTokens,
                t.OutputTokens,
                t.CacheReadTokens,
                t.CacheCreationTokens,
                t.Model,
                t.IsApiError,
                t.ModelCalls,
                t.Timestamp,
            })
            .ToListAsync(ct);
        return rows.Select(row => (row.AgentSessionId, new TranscriptContextRow(
            row.Sequence, row.Kind, row.Text,
            row.InputTokens, row.OutputTokens, row.CacheReadTokens, row.CacheCreationTokens,
            row.Model, row.IsApiError, row.ModelCalls, row.Timestamp))).ToList();
    }
}
