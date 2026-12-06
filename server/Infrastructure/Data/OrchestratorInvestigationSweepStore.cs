using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Microsoft.EntityFrameworkCore;

namespace Antiphon.Server.Infrastructure.Data;

public sealed class OrchestratorInvestigationSweepStore(AppDbContext db) : IOrchestratorInvestigationSweepStore
{
    /// <summary>
    /// <c>InstructionBundles.Orchestrator</c> (Antiphon.Server, which this assembly cannot see), kept a constant so the
    /// bundle filter stays a SQL literal; OrchestratorInvestigationSweepUnitTests pins the two together.
    /// </summary>
    internal const string OrchestratorBundleKey = "orchestrator";

    public Task<List<Guid>> ListDispatchingSessionIdsAsync(DateTime cutoff, CancellationToken ct) =>
        db.AgentTasks.AsNoTracking()
            .Where(t => t.ParentSessionId != null && t.CreatedAt >= cutoff)
            .Select(t => t.ParentSessionId!.Value)
            .Distinct()
            .ToListAsync(ct);

    public async Task<List<string>> ListOrchestratorBundleSessionTextsAsync(CancellationToken ct)
    {
        var bundleAgentIds = await db.AgentBundleAttachments.AsNoTracking()
            .Where(a => a.BundleKey == OrchestratorBundleKey)
            .Select(a => a.AgentId)
            .ToListAsync(ct);
        if (bundleAgentIds.Count == 0)
            return [];

        return await db.Agents.AsNoTracking()
            .Where(a => bundleAgentIds.Contains(a.Id) && a.PersistentSessionId != null)
            .Select(a => a.PersistentSessionId!)
            .ToListAsync(ct);
    }

    public Task<List<Guid>> ListOrchestratorTaskSessionIdsAsync(DateTime cutoff, CancellationToken ct) =>
        db.AgentTasks.AsNoTracking()
            .Where(t => t.Kind == AgentTaskKind.Orchestrator
                && t.AgentSessionId != null
                && t.CreatedAt >= cutoff)
            .Select(t => t.AgentSessionId!.Value)
            .Distinct()
            .ToListAsync(ct);

    public Task<List<OrchestratorInvestigationEntry>> ListEntriesAfterAsync(
        Guid sessionId, long watermark, CancellationToken ct) =>
        db.TranscriptEntries.AsNoTracking()
            .Where(e => e.AgentSessionId == sessionId && e.Sequence > watermark)
            .OrderBy(e => e.Sequence)
            .Select(e => new OrchestratorInvestigationEntry(
                e.Sequence, e.Kind, e.Timestamp, e.ToolName, e.ToolInput, e.ToolUseId, e.Text))
            .ToListAsync(ct);

    public Task<List<OrchestratorInvestigationEntry>> ListLookbackEntriesAsync(
        Guid sessionId, long watermark, CancellationToken ct) =>
        db.TranscriptEntries.AsNoTracking()
            .Where(e => e.AgentSessionId == sessionId
                && e.Sequence <= watermark
                && e.Sequence > watermark - 256)
            .OrderBy(e => e.Sequence)
            .Select(e => new OrchestratorInvestigationEntry(
                e.Sequence, e.Kind, e.Timestamp, e.ToolName, e.ToolInput, e.ToolUseId, e.Text))
            .ToListAsync(ct);

    public async Task<List<DateTime>> ListDispatchTimesAsync(Guid sessionId, CancellationToken ct)
    {
        var dispatches = await db.AgentTasks.AsNoTracking()
            .Where(t => t.ParentSessionId == sessionId)
            .Select(t => new { t.CreatedAt, t.DispatchedAt })
            .ToListAsync(ct);
        return dispatches.Select(d => d.DispatchedAt ?? d.CreatedAt).ToList();
    }

    public async Task<List<(string Body, DateTime SentAt)>> ListSentReportsAsync(Guid sessionId, CancellationToken ct)
    {
        var reports = await db.SessionQueuedMessages.AsNoTracking()
            .Where(m => m.AgentSessionId == sessionId
                && (m.Origin == QueuedMessageOrigin.Delegation || m.Origin == QueuedMessageOrigin.Check)
                && m.Status == QueuedMessageStatus.Sent
                && m.SentAt != null)
            .Select(m => new { m.Body, m.SentAt })
            .ToListAsync(ct);
        return reports.Select(r => (r.Body, r.SentAt!.Value)).ToList();
    }

    public Task<List<string?>> ListInvestigationReasonsAsync(Guid sessionId, CancellationToken ct) =>
        db.AgentIncidents.AsNoTracking()
            .Where(i => i.SessionId == sessionId && i.Kind == AgentIncidentKind.OrchestratorInvestigation)
            .Select(i => i.FailureReason)
            .ToListAsync(ct);

    public Task<AgentIncident?> FindRunIncidentAsync(Guid sessionId, string runStartKey, CancellationToken ct) =>
        db.AgentIncidents
            .Where(i => i.SessionId == sessionId
                && i.Kind == AgentIncidentKind.OrchestratorInvestigation
                && i.FailureReason == runStartKey)
            .FirstOrDefaultAsync(ct);

    public void AddIncident(AgentIncident incident) => db.AgentIncidents.Add(incident);
}
