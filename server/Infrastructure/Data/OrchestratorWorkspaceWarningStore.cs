using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Microsoft.EntityFrameworkCore;

namespace Antiphon.Server.Infrastructure.Data;

public sealed class OrchestratorWorkspaceWarningStore(AppDbContext db) : IOrchestratorWorkspaceWarningStore
{
    public Task<List<AgentBundleKey>> ReadBundleAttachmentsAsync(Guid agentId, CancellationToken ct) =>
        AgentBundleAttachmentQuery.ReadAsync(db, [agentId], ct);

    public async Task<(bool Found, Guid ProjectId)> ReadBoardProjectAsync(Guid boardId, CancellationToken ct)
    {
        var board = await db.Boards.AsNoTracking()
            .Select(b => new { b.Id, b.ProjectId })
            .FirstOrDefaultAsync(b => b.Id == boardId, ct);
        return board is null ? (false, Guid.Empty) : (true, board.ProjectId);
    }

    public Task<Project?> FindProjectAsync(Guid projectId, CancellationToken ct) =>
        db.Projects.AsNoTracking()
            .FirstOrDefaultAsync(p => p.Id == projectId, ct);

    public Task<List<Project>> ListRepositoryPathCandidatesAsync(string pattern, CancellationToken ct) =>
        db.Projects.AsNoTracking()
            .Where(WorkingDirectoryQuery.ForPattern<Project>(p => p.LocalRepositoryPath, pattern))
            .ToListAsync(ct);

    public Task<bool> HasWarningAsync(Guid agentId, string key, CancellationToken ct) =>
        db.AgentIncidents.AsNoTracking().AnyAsync(
            i => i.AgentId == agentId
                && i.Kind == AgentIncidentKind.OrchestratorWorkspaceUnconfigured
                && i.FailureReason == key,
            ct);

    public void AddIncident(AgentIncident incident) => db.AgentIncidents.Add(incident);
}
