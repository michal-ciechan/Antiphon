using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Entities;
using Microsoft.EntityFrameworkCore;

namespace Antiphon.Server.Infrastructure.Data;

public sealed class DiagnosticsBundleStore(AppDbContext db) : IDiagnosticsBundleStore
{
    public Task<List<string>> ListProjectDirectoriesAsync(CancellationToken ct) =>
        db.Projects.AsNoTracking()
            .Where(p => p.LocalRepositoryPath != null && p.LocalRepositoryPath != "")
            .Select(p => p.LocalRepositoryPath!)
            .ToListAsync(ct);

    public Task<string?> FindAgentWorkingDirectoryAsync(Guid agentId, CancellationToken ct) =>
        db.Agents.AsNoTracking()
            .Where(a => a.Id == agentId)
            .Select(a => a.WorkingDirectory)
            .FirstOrDefaultAsync(ct);

    public Task<AgentSession?> FindSessionAsync(Guid sessionId, CancellationToken ct) =>
        db.AgentSessions.AsNoTracking()
            .FirstOrDefaultAsync(s => s.Id == sessionId, ct);

    public async Task<bool> IsWorkingAsync(Guid sessionId, string caller, CancellationToken ct) =>
        (await TranscriptWorkingStateQuery.ReadAsync(db, [sessionId], ct, caller))[sessionId];

    public Task<List<SessionQueuedMessage>> ListQueuedMessagesAsync(Guid sessionId, CancellationToken ct) =>
        db.SessionQueuedMessages.AsNoTracking()
            .Where(m => m.AgentSessionId == sessionId)
            .OrderBy(m => m.Sequence)
            .ToListAsync(ct);

    public async Task<List<DiagnosticsIncidentRow>> ListIncidentsAsync(Guid sessionId, Guid? agentId, CancellationToken ct) =>
        (await db.AgentIncidents.AsNoTracking()
            .Where(i => i.SessionId == sessionId
                || (agentId != null && i.AgentId == agentId))
            .OrderByDescending(i => i.CreatedAt)
            .Take(50)
            .Select(i => new
            {
                i.Id, i.AgentId, i.SessionId,
                kind = i.Kind.ToString(),
                severity = i.Severity.ToString(),
                i.Message, i.ExitCode, i.ExitSignal, i.FailureReason, i.CreatedAt
            })
            .ToListAsync(ct))
        .Select(i => new DiagnosticsIncidentRow(i.Id, i.AgentId, i.SessionId, i.kind, i.severity, i.Message,
            i.ExitCode, i.ExitSignal, i.FailureReason, i.CreatedAt))
        .ToList();

    public async Task<List<DiagnosticsTranscriptKindRow>> ListTranscriptKindsAsync(Guid sessionId, CancellationToken ct) =>
        (await db.TranscriptEntries.AsNoTracking()
            .Where(t => t.AgentSessionId == sessionId)
            .OrderByDescending(t => t.Sequence)
            .Take(200)
            .Select(t => new
            {
                seq = t.Sequence,
                ts = t.Timestamp,
                kind = t.Kind,
                role = t.Role,
                len = t.Text == null ? 0 : t.Text.Length
            })
            .ToListAsync(ct))
        .Select(t => new DiagnosticsTranscriptKindRow(t.seq, t.ts, t.kind, t.role, t.len))
        .ToList();
}
