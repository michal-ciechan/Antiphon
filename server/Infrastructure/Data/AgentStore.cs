using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace Antiphon.Server.Infrastructure.Data;

/// <summary>
/// CARD-1729 Phase 9, round (d): <see cref="IAgentStore"/> over the caller's context. Each query is the one
/// <c>AgentService</c> ran. The row locks stay <c>SELECT * ... FOR UPDATE</c>. The specialist disqualify stays the
/// conditional <c>ExecuteUpdate</c>.
/// </summary>
public sealed class AgentStore : IAgentStore
{
    private readonly AppDbContext db;

    public AgentStore(AppDbContext db)
    {
        this.db = db;
        Attachments = new AgentBundleAttachmentStore(db);
        ContextUsage = new SessionContextUsageStore(db);
        PoolRelease = new PoolDelegateReleaseStore(db);
        Endpoints = new ProviderEndpointSettingsStore(db);
    }

    public IAgentBundleAttachmentStore Attachments { get; }

    public ISessionContextUsageStore ContextUsage { get; }

    public IPoolDelegateReleaseStore PoolRelease { get; }

    public IProviderEndpointSettingsStore Endpoints { get; }

    public Task<List<Agent>> ListSummariesAsync(CancellationToken ct) => ListSummariesAsync(hideStoppedWorkers: false, includeArchived: false, ct);

    public Task<List<Agent>> ListSummariesAsync(bool hideStoppedWorkers, bool includeArchived, CancellationToken ct) =>
        db.Agents
            .AsNoTracking()
            .Where(a => includeArchived || a.WorkerArchivedAt == null)
            .Where(a => !hideStoppedWorkers || !(a.IsPoolDelegate && a.Status == AgentStatus.Stopped))
            .Include(a => a.DefaultWorkflowTemplate)
            .Include(a => a.Board)
            .Include(a => a.QueueCards)
            .Include(a => a.TuiProfile)!.ThenInclude(p => p!.ActiveRevision)
            .OrderBy(a => a.Name)
            .ToListAsync(ct);

    public async Task<bool> RestoreWorkerAsync(Guid id, DateTime now, CancellationToken ct) =>
        await db.Agents.Where(a => a.Id == id && (a.WorkerArchivedAt != null || a.WorkerArchiveMarkedAt != null))
            .ExecuteUpdateAsync(u => u.SetProperty(a => a.WorkerArchivedAt, (DateTime?)null)
                .SetProperty(a => a.WorkerArchiveMarkedAt, (DateTime?)null)
                .SetProperty(a => a.UpdatedAt, now), ct) == 1;

    public Task<Agent?> FindUntrackedAsync(Guid id, CancellationToken ct) =>
        db.Agents.AsNoTracking().FirstOrDefaultAsync(a => a.Id == id, ct);

    public Task<Agent?> FindTrackedAsync(Guid id, CancellationToken ct) =>
        db.Agents.FirstOrDefaultAsync(a => a.Id == id, ct);

    public Task<Agent?> LoadDetailAsync(Guid id, bool asNoTracking, CancellationToken ct)
    {
        var query = db.Agents
            .Include(a => a.DefaultWorkflowTemplate)
            .Include(a => a.Board)
            .Include(a => a.TuiProfile)!.ThenInclude(p => p!.ActiveRevision)
            .Include(a => a.QueueCards)
                .ThenInclude(c => c.Board)
            .Include(a => a.QueueCards)
                .ThenInclude(c => c.ActiveWorkflowRun)!.ThenInclude(r => r!.CurrentStage)
            .AsSplitQuery();
        if (asNoTracking)
            query = query.AsNoTracking();
        return query.FirstOrDefaultAsync(a => a.Id == id, ct);
    }

    public Task<List<AgentIncidentDto>> ListIncidentsAsync(Guid agentId, int take, CancellationToken ct) =>
        db.AgentIncidents
            .AsNoTracking()
            .Where(i => i.AgentId == agentId)
            .OrderByDescending(i => i.CreatedAt)
            .Take(take)
            .Select(i => new AgentIncidentDto(
                i.Id, i.AgentId!.Value, i.SessionId, i.Kind, i.Severity, i.Message, i.ExitCode, i.FailureReason, i.CreatedAt, i.ExitSignal))
            .ToListAsync(ct);

    public Task<Dictionary<Guid, AgentSupervisionState>> LoadSupervisionAsync(
        IReadOnlyCollection<Guid> agentIds, CancellationToken ct) =>
        db.AgentSupervisionStates
            .AsNoTracking()
            .Where(s => agentIds.Contains(s.AgentId))
            .ToDictionaryAsync(s => s.AgentId, ct);

    public Task<List<AgentLiveSessionRow>> LoadLiveSessionsAsync(
        IReadOnlyCollection<Guid> sessionIds, SessionStatus[] liveStatuses, CancellationToken ct) =>
        db.AgentSessions
            .AsNoTracking()
            .Where(s => sessionIds.Contains(s.Id) && liveStatuses.Contains(s.Status))
            .Select(s => new AgentLiveSessionRow(
                s.Id,
                s.DefinitionName,
                s.AgentKind,
                s.Status,
                s.Cwd,
                s.CreatedAt,
                s.StartedAt,
                s.LastSeenAt,
                s.EndedAt,
                s.ExitCode,
                s.FailureReason,
                s.TuiProfileRevisionId,
                s.EffectiveModelId,
                s.TerminationSource,
                s.ExitSignal,
                s.ExitStopIntentJson,
                s.ComposedBundleStamp,
                s.InstructionFileStamp,
                s.RunnerId != null && s.RunnerStoreId != null && s.RunnerCwd != null ? s.RunnerId : null))
            .ToListAsync(ct);

    public Task<IReadOnlyDictionary<Guid, bool>> ReadWorkingAsync(
        IReadOnlyCollection<Guid> sessionIds, string caller, CancellationToken ct) =>
        TranscriptWorkingStateQuery.ReadAsync(db, sessionIds, ct, caller);

    public Task<bool> WorkflowTemplateExistsAsync(Guid id, CancellationToken ct) =>
        db.WorkflowTemplates.AnyAsync(t => t.Id == id, ct);

    public Task<bool> BoardExistsAsync(Guid id, CancellationToken ct) =>
        db.Boards.AnyAsync(b => b.Id == id, ct);

    public Task<Board?> FindBoardWithProjectAsync(Guid id, CancellationToken ct) =>
        db.Boards.Include(b => b.Project).FirstOrDefaultAsync(b => b.Id == id, ct);

    public Task<List<Project>> ListWorkingDirectoryCandidatesAsync(string pattern, CancellationToken ct) =>
        db.Projects
            .Where(WorkingDirectoryQuery.ForPattern<Project>(p => p.LocalRepositoryPath, pattern))
            .ToListAsync(ct);

    public Task<List<Board>> ListProjectBoardsAsync(Guid projectId, CancellationToken ct) =>
        db.Boards
            .Include(b => b.Project)
            .Where(b => b.ProjectId == projectId)
            .OrderBy(b => b.Name)
            .ToListAsync(ct);

    public Task<bool> ProjectNameTakenAsync(string name, CancellationToken ct) =>
        db.Projects.AnyAsync(p => p.Name == name, ct);

    public Task<bool> BoardNameTakenAsync(Guid projectId, string name, CancellationToken ct) =>
        db.Boards.AnyAsync(b => b.ProjectId == projectId && b.Name == name, ct);

    public Task<bool> SlugTakenAsync(string slug, Guid? excludeAgentId, CancellationToken ct) =>
        db.Agents.AnyAsync(a => a.Slug == slug && a.Id != excludeAgentId, ct);

    public Task<bool> AnyTaskInStatusAsync(Guid agentId, AgentTaskStatus[] statuses, CancellationToken ct) =>
        db.AgentTasks.AnyAsync(t => t.AgentId == agentId && statuses.Contains(t.Status), ct);

    public Task DisqualifySpecialistCandidatesAsync(Guid agentId, CancellationToken ct) =>
        db.StandingSpecialistCandidateStates.Where(c => c.PhysicalAgentId == agentId)
            .ExecuteUpdateAsync(u => u.SetProperty(c => c.QualifiedAt, (DateTime?)null)
                .SetProperty(c => c.Status, c => c.Status == StandingSpecialistCandidateStatus.Quarantined
                    ? StandingSpecialistCandidateStatus.Quarantined
                    : StandingSpecialistCandidateStatus.Unqualified), ct);

    public Task<List<Guid>> ListBoardlessStandingIdsAsync(CancellationToken ct) =>
        db.Agents
            .Where(a => a.BoardId == null && !a.IsPoolDelegate && a.StandingSpecialistRole == null)
            .Select(a => a.Id)
            .ToListAsync(ct);

    public Task<List<Guid>> ListClaimedBoardIdsAsync(CancellationToken ct) =>
        db.Agents
            .Where(a => a.BoardId != null)
            .Select(a => a.BoardId!.Value)
            .ToListAsync(ct);

    public Task<Board?> FindAdoptableBoardAsync(
        Guid projectId, string name, List<Guid> claimedBoardIds, CancellationToken ct) =>
        db.Boards
            .Where(b => b.ProjectId == projectId && b.Name == name && !claimedBoardIds.Contains(b.Id))
            .OrderBy(b => b.CreatedAt)
            .FirstOrDefaultAsync(ct);

    public Task<string?> ReadPersistentSessionIdAsync(Guid agentId, CancellationToken ct) =>
        db.Agents.AsNoTracking().Where(a => a.Id == agentId).Select(a => a.PersistentSessionId).SingleAsync(ct);

    public Task<string?> ReadPersistentSessionIdOrDefaultAsync(Guid agentId, CancellationToken ct) =>
        db.Agents.AsNoTracking().Where(a => a.Id == agentId).Select(a => a.PersistentSessionId).SingleOrDefaultAsync(ct);

    public Task<AgentSession?> LockSessionUntrackedAsync(Guid sessionId, CancellationToken ct) =>
        db.AgentSessions.FromSqlInterpolated($"""SELECT * FROM "AgentSessions" WHERE "Id" = {sessionId} FOR UPDATE""")
            .AsNoTracking().SingleOrDefaultAsync(ct);

    public async Task LockAgentUntrackedAsync(Guid agentId, CancellationToken ct) =>
        await db.Agents.FromSqlInterpolated($"""SELECT * FROM "Agents" WHERE "Id" = {agentId} FOR UPDATE""")
            .AsNoTracking().SingleOrDefaultAsync(ct);

    public Task<Agent?> LockAgentTrackedAsync(Guid id, CancellationToken ct) =>
        db.Agents.FromSqlInterpolated($"""SELECT * FROM "Agents" WHERE "Id" = {id} FOR UPDATE""")
            .FirstOrDefaultAsync(ct);

    public Task ReloadAsync(object entity, CancellationToken ct) => db.Entry(entity).ReloadAsync(ct);

    public Task<bool> SessionInStatusAsync(Guid sessionId, SessionStatus[] statuses, CancellationToken ct) =>
        db.AgentSessions.AnyAsync(s => s.Id == sessionId && statuses.Contains(s.Status), ct);

    public Task<DateTime?> ReadSessionStartedAtAsync(Guid sessionId, CancellationToken ct) =>
        db.AgentSessions.AsNoTracking()
            .Where(s => s.Id == sessionId)
            .Select(s => (DateTime?)s.StartedAt)
            .SingleOrDefaultAsync(ct);

    public Task<string?> ReadSessionRunnerIdAsync(Guid sessionId, CancellationToken ct) =>
        db.AgentSessions.AsNoTracking()
            .Where(s => s.Id == sessionId)
            .Select(s => s.RunnerId)
            .SingleOrDefaultAsync(ct);

    public Task<List<Card>> ListCardsAssignedToAsync(Guid agentId, CancellationToken ct) =>
        db.Cards.Where(c => c.AssignedAgentId == agentId).ToListAsync(ct);

    public Task<Card?> FindCardWithBoardAsync(Guid cardId, CancellationToken ct) =>
        db.Cards.Include(c => c.Board).FirstOrDefaultAsync(c => c.Id == cardId, ct);

    public Task<Card?> FindCardAsync(Guid cardId, CancellationToken ct) =>
        db.Cards.FirstOrDefaultAsync(c => c.Id == cardId, ct);

    public Task<int?> MaxQueuePositionAsync(Guid agentId, CancellationToken ct) =>
        db.Cards
            .Where(c => c.AssignedAgentId == agentId && c.AgentQueuePosition != null)
            .MaxAsync(c => (int?)c.AgentQueuePosition, ct);

    public Task<List<Card>> ListAssignedCardsOrderedAsync(Guid agentId, CancellationToken ct) =>
        db.Cards
            .Where(c => c.AssignedAgentId == agentId)
            .OrderBy(c => c.AgentQueuePosition)
            .ThenBy(c => c.CreatedAt)
            .ToListAsync(ct);

    public Task<List<Card>> ListAssignedCardsExceptOrderedAsync(Guid agentId, Guid excludedCardId, CancellationToken ct) =>
        db.Cards
            .Where(c => c.AssignedAgentId == agentId && c.Id != excludedCardId)
            .OrderBy(c => c.AgentQueuePosition)
            .ThenBy(c => c.CreatedAt)
            .ToListAsync(ct);

    public Task<Dictionary<Guid, DateTime>> LoadLastPolicyRefreshAsync(
        IReadOnlyCollection<Guid> agentIds, CancellationToken ct) =>
        db.AgentIncidents.AsNoTracking()
            .Where(i => i.AgentId != null
                && agentIds.Contains(i.AgentId.Value)
                && i.Kind == AgentIncidentKind.PolicyRefreshed)
            .GroupBy(i => i.AgentId!.Value)
            .Select(g => new { g.Key, At = g.Max(i => i.CreatedAt) })
            .ToDictionaryAsync(x => x.Key, x => x.At, ct);

    public Task<Guid?> ReadBoardProjectIdAsync(Guid boardId, CancellationToken ct) =>
        db.Boards.AsNoTracking().Where(b => b.Id == boardId).Select(b => (Guid?)b.ProjectId).FirstOrDefaultAsync(ct);

    public Task<AgentTuiProfile?> FindProfileWithModelsAsync(Guid id, CancellationToken ct) =>
        db.AgentTuiProfiles
            .Include(candidate => candidate.ActiveRevision)
            .Include(candidate => candidate.Models)
            .SingleOrDefaultAsync(candidate => candidate.Id == id, ct);

    public Task<AgentTuiProfile?> FindDefaultProfileWithModelsAsync(CancellationToken ct) =>
        db.AgentTuiProfiles
            .Include(candidate => candidate.ActiveRevision)
            .Include(candidate => candidate.Models)
            .SingleOrDefaultAsync(candidate => candidate.IsDefault, ct);

    public async Task<ProfileKindRow?> ReadProfileKindAsync(Guid id, CancellationToken ct)
    {
        var row = await db.AgentTuiProfiles
            .AsNoTracking()
            .Where(p => p.Id == id)
            .Select(p => new { p.DisplayName, p.Kind })
            .SingleOrDefaultAsync(ct);
        return row is null ? null : new ProfileKindRow(row.DisplayName, row.Kind);
    }

    public Task<AgentTuiProfile?> FindProfileUntrackedAsync(Guid id, CancellationToken ct) =>
        db.AgentTuiProfiles.AsNoTracking().FirstOrDefaultAsync(p => p.Id == id, ct);

    public async Task<List<BoundChannelRow>> ListBoundChannelsAsync(Guid agentId, CancellationToken ct)
    {
        var rows = await db.ChatChannels.AsNoTracking()
            .Where(c => c.AgentId == agentId)
            .OrderBy(c => c.Provider).ThenBy(c => c.Title)
            .Select(c => new { c.Provider, Title = c.Title ?? c.ExternalId })
            .ToListAsync(ct);
        return rows.Select(c => new BoundChannelRow(c.Provider, c.Title)).ToList();
    }

    public void Add(Project project) => db.Projects.Add(project);

    public void Add(Board board) => db.Boards.Add(board);

    public void Add(Agent agent) => db.Agents.Add(agent);

    public void Remove(Agent agent) => db.Agents.Remove(agent);

    public bool IsSaveFailure(Exception exception) => exception is DbUpdateException;

    public bool IsConcurrencyConflict(Exception exception) => exception is DbUpdateConcurrencyException;

    public bool IsGeneratedNameCollision(Exception exception) =>
        exception is DbUpdateException
        {
            InnerException: PostgresException
            {
                SqlState: PostgresErrorCodes.UniqueViolation,
                ConstraintName: "IX_Agents_Slug" or "IX_Boards_ProjectId_Name" or "IX_Projects_Name"
            }
        };

    public string DescribeSaveFailure(Exception exception) =>
        exception is DbUpdateException update
            ? TranscriptBindingIncidentStore.DescribeDbFailure(update)
            : DispatchFailureText.Detail(exception.GetBaseException());
}
