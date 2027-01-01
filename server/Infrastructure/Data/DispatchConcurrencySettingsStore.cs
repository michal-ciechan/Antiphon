using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace Antiphon.Server.Infrastructure.Data;

public sealed class DispatchConcurrencySettingsStore(AppDbContext db) : IDispatchConcurrencySettingsStore
{
    public Task<DispatchConcurrencySettings?> FindScopeAsync(string scope, bool tracking, CancellationToken ct) =>
        (tracking ? db.DispatchConcurrencySettings : db.DispatchConcurrencySettings.AsNoTracking())
            .SingleOrDefaultAsync(row => row.ScopeKey == scope, ct);

    public Task<List<DispatchConcurrencySettings>> ReadScopesAsync(string[] scopes, CancellationToken ct) =>
        db.DispatchConcurrencySettings.AsNoTracking().Where(row => scopes.Contains(row.ScopeKey)).ToListAsync(ct);

    public Task<Guid?> FindSettingsIdAsync(string scope, CancellationToken ct) =>
        db.DispatchConcurrencySettings.AsNoTracking().Where(row => row.ScopeKey == scope)
            .Select(row => (Guid?)row.Id).SingleOrDefaultAsync(ct);

    public Task<List<DispatchConcurrencyRevision>> ListRevisionsAsync(Guid settingsId, long? beforeRevision, int take, CancellationToken ct)
    {
        var query = db.DispatchConcurrencyRevisions.AsNoTracking().Where(row => row.SettingsId == settingsId);
        if (beforeRevision is long before)
            query = query.Where(row => row.Revision < before);
        return query.OrderByDescending(row => row.Revision).Take(take).ToListAsync(ct);
    }

    public Task<List<TaskPopulationRow>> ReadOpenAsync(Guid? projectId, CancellationToken ct) =>
        db.AgentTasks.AsNoTracking().Where(AgentTaskRoles.NotSpecialist)
            .Where(task => task.ProjectId == projectId
                && (task.Status == AgentTaskStatus.Queued || task.Status == AgentTaskStatus.Dispatched
                    || task.Status == AgentTaskStatus.Working))
            .Select(task => new TaskPopulationRow(task.Id, task.ProjectId, task.Role, task.Status,
                task.CreatedAt, task.CapacityWaitRetained, task.Title, null)).ToListAsync(ct);

    public Task<bool> ProjectExistsAsync(Guid projectId, CancellationToken ct) =>
        db.Projects.AsNoTracking().AnyAsync(project => project.Id == projectId, ct);

    public async Task<(long Global, long Project)> CurrentRevisionsAsync(Guid? projectId, CancellationToken ct)
    {
        var global = await db.DispatchConcurrencySettings.AsNoTracking()
            .Where(row => row.ScopeKey == DispatchConcurrencySettings.GlobalScopeKey)
            .Select(row => row.Revision).SingleAsync(ct);
        if (projectId is not Guid id)
            return (global, 0);
        var project = await db.DispatchConcurrencySettings.AsNoTracking()
            .Where(row => row.ScopeKey == id.ToString("D"))
            .Select(row => (long?)row.Revision).SingleOrDefaultAsync(ct);
        return (global, project ?? 0);
    }

    public void AddSettings(DispatchConcurrencySettings row) => db.DispatchConcurrencySettings.Add(row);
    public void AddRevision(DispatchConcurrencyRevision row) => db.DispatchConcurrencyRevisions.Add(row);

    public void DetachSettingsAndRevisions()
    {
        foreach (var entry in db.ChangeTracker.Entries<DispatchConcurrencySettings>().ToList())
            entry.State = EntityState.Detached;
        foreach (var entry in db.ChangeTracker.Entries<DispatchConcurrencyRevision>().ToList())
            entry.State = EntityState.Detached;
    }

    public bool IsInitializationWriteFailure(Exception exception) => exception is DbUpdateException;

    public bool IsRevisionWriteConflict(Exception exception)
    {
        if (exception is DbUpdateConcurrencyException)
            return true;
        if (exception is not DbUpdateException)
            return false;
        for (var current = exception.InnerException; current is not null; current = current.InnerException)
        {
            if (current is PostgresException pg
                && pg.SqlState is PostgresErrorCodes.UniqueViolation or PostgresErrorCodes.SerializationFailure)
                return true;
        }
        return false;
    }
}
