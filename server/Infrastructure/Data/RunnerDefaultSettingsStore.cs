using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Entities;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace Antiphon.Server.Infrastructure.Data;

public sealed class RunnerDefaultSettingsStore(AppDbContext db) : IRunnerDefaultSettingsStore
{
    private IQueryable<RunnerRoutingSettings> Settings => db.RunnerRoutingSettings.Include(s => s.KindDefaults);

    public Task<RunnerRoutingSettings?> FindSnapshotAsync(CancellationToken ct) =>
        Settings.AsNoTracking().SingleOrDefaultAsync(s => s.Id == RunnerRoutingSettings.SingletonKey, ct);

    public Task<RunnerRoutingSettings> LoadSettingsAsync(CancellationToken ct) =>
        Settings.SingleAsync(s => s.Id == RunnerRoutingSettings.SingletonKey, ct);

    public Task<RunnerRoutingSettings> ReadSettingsAsync(CancellationToken ct) =>
        Settings.AsNoTracking().SingleAsync(s => s.Id == RunnerRoutingSettings.SingletonKey, ct);

    public Task<List<RunnerRoutingRevision>> ListRevisionsAsync(long? beforeRevision, int take, CancellationToken ct)
    {
        var query = db.RunnerRoutingRevisions.AsNoTracking()
            .Where(r => r.SettingsId == RunnerRoutingSettings.SingletonKey);
        if (beforeRevision is long before)
            query = query.Where(r => r.Revision < before);
        return query.OrderByDescending(r => r.Revision).Take(take).ToListAsync(ct);
    }

    public void AddSettings(RunnerRoutingSettings settings) => db.RunnerRoutingSettings.Add(settings);

    public void AddRevision(RunnerRoutingRevision revision) => db.RunnerRoutingRevisions.Add(revision);

    public void RemoveKindDefaults(RunnerRoutingSettings settings) => db.RunnerKindDefaults.RemoveRange(settings.KindDefaults);

    public void AddKindDefault(RunnerKindDefault kindDefault) => db.RunnerKindDefaults.Add(kindDefault);

    public async Task<bool> TrySaveInitializationAsync(CancellationToken ct)
    {
        try
        {
            await db.SaveChangesAsync(ct);
            return true;
        }
        catch (DbUpdateException)
        {
            db.ChangeTracker.Clear();
            return false;
        }
    }

    public async Task<Exception?> SaveRevisionAsync(CancellationToken ct)
    {
        try
        {
            await db.SaveChangesAsync(ct);
            return null;
        }
        catch (DbUpdateException ex) when (IsDefaultsConflict(ex))
        {
            return ex;
        }
    }

    private static bool IsDefaultsConflict(DbUpdateException ex)
    {
        if (ex is DbUpdateConcurrencyException)
            return true;
        for (var current = ex.InnerException; current is not null; current = current.InnerException)
        {
            if (current is PostgresException pg
                && pg.SqlState is PostgresErrorCodes.UniqueViolation or PostgresErrorCodes.SerializationFailure)
                return true;
        }

        return false;
    }
}
