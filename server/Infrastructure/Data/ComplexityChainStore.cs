using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace Antiphon.Server.Infrastructure.Data;

public sealed class ComplexityChainStore(AppDbContext db, IUnitOfWork work) : IComplexityChainStore
{
    public async Task<ComplexityChain?> FindActiveAsync(
        AgentTaskRole? role, TaskComplexity complexity, TimeProvider time, CancellationToken ct)
    {
        var live = await SweepExpiredAsync(db.ComplexityChains
            .Where(c => c.ClearedAt == null && c.Complexity == complexity && c.Role == role), time, ct);
        return live.FirstOrDefault();
    }

    public async Task<IReadOnlyList<ComplexityChain>> ListActiveRoleCellsAsync(TimeProvider time, CancellationToken ct) =>
        await SweepExpiredAsync(db.ComplexityChains.Where(c => c.ClearedAt == null && c.Role != null), time, ct);

    public Task<ComplexityChainAgentLabel?> FindAgentLabelAsync(Guid id, CancellationToken ct) =>
        db.Agents.AsNoTracking().Where(a => a.Id == id)
            .Select(a => new ComplexityChainAgentLabel(a.Name, a.Kind)).SingleOrDefaultAsync(ct);

    public void Add(ComplexityChain chain) => db.ComplexityChains.Add(chain);

    public async Task<ChainWriteConflict?> TrySaveChainAsync(CancellationToken ct)
    {
        try
        {
            await work.SaveAsync(ct);
            return null;
        }
        catch (DbUpdateException ex) when (IsLostRace(ex))
        {
            return new ChainWriteConflict(ex);
        }
    }

    private static bool IsLostRace(DbUpdateException ex)
    {
        if (ex is DbUpdateConcurrencyException)
            return true;
        for (var current = ex.InnerException; current is not null; current = current.InnerException)
        {
            if (current is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation } pg
                && pg.ConstraintName == "IX_ComplexityChains_Role_Complexity_Active")
                return true;
        }

        return false;
    }

    /// <summary>
    /// Reads the active rows and clears the expired ones, rotating their token like any clear
    /// (CARD-1275), so a writer that read such a row before the sweep loses its save. A sweep
    /// that loses to a writer forgets its copies of the rows it cleared and reads again; the
    /// writer's row stands. After the last attempt it forgets them too before the error
    /// propagates, so the shared context does not send the stale clear with the caller's next
    /// save (CARD-1278: a default-tier task create that catches the error).
    /// </summary>
    private async Task<List<ComplexityChain>> SweepExpiredAsync(
        IQueryable<ComplexityChain> active,
        TimeProvider time, CancellationToken ct)
    {
        for (var attempt = 1; ; attempt++)
        {
            var rows = await active.ToListAsync(ct);
            var now = time.GetUtcNow().UtcDateTime;
            var live = new List<ComplexityChain>(rows.Count);
            var cleared = new List<ComplexityChain>();
            foreach (var row in rows)
            {
                if (row.ClearIfExpired(now))
                {
                    cleared.Add(row);
                    continue;
                }

                live.Add(row);
            }

            if (cleared.Count == 0)
                return live;
            try
            {
                await work.SaveAsync(ct);
                return live;
            }
            catch (DbUpdateConcurrencyException ex) when (ex.Entries.All(e => e.Entity is ComplexityChain))
            {
                // Forget the rows that did not lose as well: their SaveChanges failed with the
                // lost one, and the next read takes what the database holds.
                foreach (var entry in ex.Entries)
                    entry.State = EntityState.Detached;
                foreach (var row in cleared)
                    db.Entry(row).State = EntityState.Detached;
                if (attempt >= IComplexityChainStore.WriteAttempts)
                    throw;
            }
        }
    }
}
