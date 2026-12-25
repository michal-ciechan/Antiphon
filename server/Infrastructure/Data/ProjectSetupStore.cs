using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Application.Interfaces;
using Microsoft.EntityFrameworkCore;

namespace Antiphon.Server.Infrastructure.Data;

public sealed class ProjectSetupStore(AppDbContext db) : IProjectSetupStore
{
    public Task<Project?> ReadProjectAsync(Guid projectId, CancellationToken ct) =>
        db.Projects
            .AsNoTracking()
            .FirstOrDefaultAsync(p => p.Id == projectId, ct);

    public Task<List<Board>> ReadBoardsAsync(Guid projectId, CancellationToken ct) =>
        db.Boards
            .AsNoTracking()
            .Include(b => b.Columns)
            .Where(b => b.ProjectId == projectId)
            .ToListAsync(ct);

    public Task<List<Agent>> ReadBoardAgentsAsync(List<Guid> boardIds, CancellationToken ct) =>
        db.Agents
            .AsNoTracking()
            .Include(a => a.TuiProfile)
            .Where(a => !a.IsPoolDelegate)
            .Where(a => a.BoardId != null && boardIds.Contains(a.BoardId.Value))
            .ToListAsync(ct);

    public Task<List<Agent>> ReadPathCandidatesAsync(string pattern, CancellationToken ct) =>
        db.Agents
                .AsNoTracking()
                .Include(a => a.TuiProfile)
                .Where(a => !a.IsPoolDelegate)
                .Where(WorkingDirectoryQuery.ForPattern<Agent>(a => a.WorkingDirectory, pattern))
                .ToListAsync(ct);

    public Task<List<AgentBundleKey>> ReadAttachmentsAsync(List<Guid> agentIds, CancellationToken ct) =>
        agentIds.Count == 0 ? Task.FromResult<List<AgentBundleKey>>([]) : AgentBundleAttachmentQuery.ReadAsync(db, agentIds, ct);

    public Task<AgentTuiProfile?> ReadDefaultProfileAsync(CancellationToken ct) =>
        db.AgentTuiProfiles
            .AsNoTracking()
            .FirstOrDefaultAsync(p => p.IsDefault, ct);

    public Task<bool> HasTemplateAsync(CancellationToken ct) =>
        db.WorkflowTemplates.AnyAsync(ct);

    public Task<bool> HasBoundChannelAsync(List<Guid> agentIds, CancellationToken ct) =>
        db.ChatChannels.AnyAsync(
                c => c.AgentId != null && agentIds.Contains(c.AgentId.Value),
                ct);

    public Task<List<AgentTuiProfileSummaryDto>> ReadCatalogProfilesAsync(CancellationToken ct) =>
        db.AgentTuiProfiles
            .AsNoTracking()
            .Where(p => p.IsEnabled)
            .OrderBy(p => p.DisplayName)
            .Select(p => new AgentTuiProfileSummaryDto(
                p.Id,
                p.DisplayName,
                p.Kind,
                p.IsDefault,
                p.ActiveRevisionId != null))
            .ToListAsync(ct);

    public Task<Project?> FindProjectForUpdateAsync(Guid projectId, CancellationToken ct) =>
        db.Projects.FirstOrDefaultAsync(p => p.Id == projectId, ct);
}
