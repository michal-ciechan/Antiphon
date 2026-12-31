using Antiphon.Server.Application.Interfaces;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace Antiphon.Server.Infrastructure.Data;

// CARD-2896 S3. What the task retention passes need from the delete plan: its holds, members and table statistics.
public sealed partial class DataRetentionStore
{
    private static readonly object PlanGate = new();
    private static (IReadOnlyList<TaskTreeDeleteStep> Steps, IReadOnlyList<TaskTreeRestrictEdge> Edges)? _plan;

    /// <summary>The delete plan and its restrict edges, built once from the model (the model does not change at run time).</summary>
    private (IReadOnlyList<TaskTreeDeleteStep> Steps, IReadOnlyList<TaskTreeRestrictEdge> Edges) Plan()
    {
        lock (PlanGate)
        {
            if (_plan is { } plan)
                return plan;
            var steps = TaskTreeDeletePlan.Build(db.Model);
            _plan = (steps, TaskTreeDeletePlan.RestrictEdges(db.Model, steps));
            return _plan.Value;
        }
    }

    public async Task<List<Guid>> ReadTaskRetentionMembersAsync(IReadOnlyCollection<Guid> roots, CancellationToken ct)
    {
        if (roots.Count == 0)
            return [];
        var ids = roots.Distinct().ToArray();
        return await db.AgentTasks.AsNoTracking().Where(t => ids.Contains(t.RootTaskId)).Select(t => t.Id).ToListAsync(ct);
    }

    public async Task<List<TaskRetentionReference>> ReadTaskRetentionRestrictHoldsAsync(IReadOnlyCollection<Guid> roots,
        CancellationToken ct)
    {
        if (roots.Count == 0)
            return [];
        var members = (await ReadTaskRetentionMembersAsync(roots, ct)).ToArray();
        var rootIds = roots.Distinct().ToArray();
        var result = new List<TaskRetentionReference>();
        foreach (var edge in Plan().Edges)
        {
            var held = await db.Database.SqlQueryRaw<Guid>(edge.HoldSql,
                    new NpgsqlParameter(TaskTreeDeletePlan.MembersParameter.TrimStart('@'), members),
                    new NpgsqlParameter(TaskTreeDeletePlan.RootsParameter.TrimStart('@'), rootIds))
                .ToListAsync(ct);
            result.AddRange(held.Distinct().Select(member => new TaskRetentionReference(edge.Name, null, member)));
        }
        return result;
    }

    public async Task<TaskRetentionStatistics> EnsureTaskRetentionStatisticsAsync(CancellationToken ct)
    {
        var tables = TaskReferenceInventory.References.Select(r => r.Table)
            .Concat(Plan().Steps.Select(s => s.Table))
            .Append("AgentTasks").Append("AgentTaskEvents")
            .Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
        var missing = await MissingStatisticsAsync(tables, ct);
        if (missing.Count == 0)
            return new([], null);
        foreach (var table in missing)
            await db.Database.ExecuteSqlRawAsync($"""ANALYZE "{table}" """, ct);
        // ANALYZE skips a table it may not analyze with a warning, not an error: look again.
        var still = await MissingStatisticsAsync(missing.ToArray(), ct);
        return still.Count == 0
            ? new(missing, null)
            : new(missing.Except(still).ToList(),
                $"no table statistics for {string.Join(", ", still)} and ANALYZE did not add them (it needs the table owner)");
    }

    private async Task<List<string>> MissingStatisticsAsync(string[] tables, CancellationToken ct) =>
        await db.Database.SqlQueryRaw<string>("""
            SELECT c.relname::text AS "Value"
            FROM pg_class c
            JOIN pg_namespace n ON n.oid = c.relnamespace
            LEFT JOIN pg_stat_user_tables s ON s.relid = c.oid
            WHERE n.nspname = current_schema() AND c.relkind = 'r' AND c.relname = ANY(@tables)
                AND (c.reltuples < 0 OR (s.last_analyze IS NULL AND s.last_autoanalyze IS NULL))
            ORDER BY c.relname
            """, new NpgsqlParameter("tables", tables)).ToListAsync(ct);

    public IDisposable UseTaskRetentionCommandTimeout(int seconds)
    {
        var previous = db.Database.GetCommandTimeout();
        db.Database.SetCommandTimeout(seconds);
        return new CommandTimeoutScope(db, previous);
    }

    private sealed class CommandTimeoutScope(AppDbContext db, int? previous) : IDisposable
    {
        public void Dispose() => db.Database.SetCommandTimeout(previous);
    }
}
