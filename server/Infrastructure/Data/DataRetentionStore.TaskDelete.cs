using System.Diagnostics;
using Antiphon.Server.Application.Interfaces;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace Antiphon.Server.Infrastructure.Data;

// CARD-2896 S3. What the task retention passes need from the delete plan: its holds, members, table statistics and the delete.
public sealed partial class DataRetentionStore
{
    private sealed record LockedMember(Guid Id, Guid RootTaskId);
    private sealed record ChangedRow(Guid? Member, string Row);

    private sealed record TreeSize(Guid? Member, int Rows, long Bytes);

    public async Task<TaskRetentionDeleteBatchResult> DeleteTaskRetentionBatchAsync(TaskRetentionDeleteBatch batch,
        Func<TaskRetentionFreshBatch, CancellationToken, Task<IReadOnlyDictionary<Guid, TaskRetentionRefusal>>> check, CancellationToken ct)
    {
        var started = Stopwatch.GetTimestamp();
        long Elapsed() => (long)Stopwatch.GetElapsedTime(started).TotalMilliseconds;
        var roots = batch.Roots.Distinct().Order().ToArray();
        var refused = new Dictionary<Guid, TaskRetentionRefusal>();
        var (steps, _) = Plan();

        // The wide check, before any lock: the scoped reads can take a while on a big table, and a writer must not wait for them.
        // Rows written after this snapshot's oldest open transaction are read again inside the locks.
        var since = await db.Database.SqlQueryRaw<long>(
            """SELECT pg_snapshot_xmin(pg_current_snapshot())::text::bigint AS "Value" """).SingleAsync(ct);
        var wideMembers = await db.AgentTasks.AsNoTracking().Where(t => roots.Contains(t.RootTaskId))
            .Select(t => new { t.Id, t.RootTaskId }).ToDictionaryAsync(t => t.Id, t => t.RootTaskId, ct);
        var wideReferences = await ReadTaskRetentionReferencesForAsync(wideMembers.Keys, batch.Cutoff, ct);
        var wideRestrict = await ReadTaskRetentionRestrictHoldsAsync(roots, ct);
        var wideFacts = await ReadTaskRetentionTreeFactsAsync(roots, ct);
        foreach (var (root, refusal) in await check(new(wideMembers, wideFacts, [.. wideReferences, .. wideRestrict]), ct))
            refused[root] = refusal;
        foreach (var root in roots.Where(r => !refused.ContainsKey(r) && !wideMembers.ContainsValue(r)))
            refused[root] = new(TaskRetentionRefusal.Gone, true);
        var checkMs = Elapsed();
        var candidates = roots.Where(r => !refused.ContainsKey(r)).ToArray();

        long lockedAt = 0;
        long Locked() => lockedAt == 0 ? 0 : (long)Stopwatch.GetElapsedTime(lockedAt).TotalMilliseconds;
        TaskRetentionDeleteBatchResult Result(TaskRetentionBatchStatus status, string? detail, List<TaskTreeArchiveContent>? trees = null,
            int tasks = 0) =>
            new(status, detail, trees?.Select(t => t.RootTaskId).ToList() ?? [], tasks, trees?.Sum(t => t.RowCount) ?? 0,
                trees?.Sum(t => t.Bytes) ?? 0, status == TaskRetentionBatchStatus.Committed ? refused : new Dictionary<Guid, TaskRetentionRefusal>(),
                Elapsed())
            { CheckMilliseconds = checkMs, LockedMilliseconds = Locked() };

        if (candidates.Length == 0)
        {
            await RemoveMarksAsync(ct);
            return Result(TaskRetentionBatchStatus.Committed, null);
        }

        // The whole transaction has one time limit: the token cancels the running statement when it is spent.
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(batch.TransactionLimit);
        var token = limit.Token;
        try
        {
            await using var tx = await work.BeginAsync(token, joinExisting: false);
            // The deleter gives way well before PostgreSQL would look for a deadlock.
            var deadlock = await db.Database.SqlQueryRaw<double>(
                """SELECT EXTRACT(EPOCH FROM current_setting('deadlock_timeout')::interval) * 1000 AS "Value" """).SingleAsync(token);
            var lockMs = (long)Math.Max(1, Math.Min(batch.LockTimeout.TotalMilliseconds, deadlock / 2));
            var statementMs = (long)Math.Max(1, batch.TransactionLimit.TotalMilliseconds);
            await db.Database.ExecuteSqlRawAsync(
                $"SELECT set_config('lock_timeout', '{lockMs}ms', true), set_config('statement_timeout', '{statementMs}ms', true)", token);

            // FOR UPDATE, not FOR NO KEY UPDATE: a new child row (its foreign key takes KEY SHARE) must wait too.
            var locked = await db.Database.SqlQueryRaw<LockedMember>(
                    """SELECT "Id", "RootTaskId" FROM "AgentTasks" WHERE "RootTaskId" = ANY(@roots) ORDER BY "Id" FOR UPDATE""",
                    new NpgsqlParameter("roots", candidates))
                .ToListAsync(token);
            lockedAt = Stopwatch.GetTimestamp();
            var memberRoots = locked.ToDictionary(m => m.Id, m => m.RootTaskId);
            foreach (var root in candidates.Where(r => !memberRoots.ContainsValue(r)))
                refused[root] = new(TaskRetentionRefusal.Gone, true);

            // Every planned row locked and sized in SQL before any row text is read: a row the check sees as closed cannot reopen
            // before the delete, a new row naming a locked one waits, and no tree past the limits is loaded.
            var sizes = await TreeSizesAsync(steps, memberRoots, token);
            long batchBytes = 0;
            foreach (var root in candidates.Where(r => !refused.ContainsKey(r)))
            {
                var (rows, bytes) = sizes.GetValueOrDefault(root);
                if (rows > batch.MaxTreeRows || bytes > batch.MaxTreeBytes)
                    refused[root] = new(TaskRetentionRefusal.OverLimit, false);
                else if (batchBytes > 0 && batchBytes + bytes > batch.MaxBatchBytes)
                    refused[root] = new(TaskRetentionRefusal.BatchFull, false);
                else
                    batchBytes += bytes;
            }

            // The short check: facts, and the references written since the wide check added to what it found.
            var considered = memberRoots.Where(p => !refused.ContainsKey(p.Value)).ToDictionary(p => p.Key, p => p.Value);
            if (considered.Count > 0)
            {
                var consideredRoots = considered.Values.Distinct().Order().ToArray();
                var age = await db.Database.SqlQueryRaw<long>(
                    """SELECT pg_current_xact_id()::text::bigint - @since + 1 AS "Value" """, new NpgsqlParameter("since", since)).SingleAsync(token);
                var changed = await ReadTaskRetentionReferencesForAsync(considered.Keys, batch.Cutoff,
                    (int)Math.Clamp(age, 1, int.MaxValue), token);
                var known = wideReferences.ToHashSet();
                var references = wideReferences.Where(r => considered.ContainsKey(r.TargetTaskId))
                    .Concat(changed.Where(r => !known.Contains(r)).Distinct())
                    .Concat(await ReadTaskRetentionRestrictHoldsAsync(consideredRoots, token))
                    .ToList();
                var facts = await ReadTaskRetentionTreeFactsAsync(consideredRoots, token);
                foreach (var (root, refusal) in await check(new(considered, facts, references), token))
                    refused.TryAdd(root, refusal);
            }

            // Restrict holds depend on the batch: a row of a tree that leaves stays and may name a row of one that goes.
            while (true)
            {
                var stay = memberRoots.Values.Where(r => !refused.ContainsKey(r)).Distinct().Order().ToArray();
                if (stay.Length == 0)
                    break;
                var held = (await ReadTaskRetentionRestrictHoldsAsync(stay, token))
                    .Where(h => memberRoots.TryGetValue(h.TargetTaskId, out var r) && !refused.ContainsKey(r))
                    .GroupBy(h => memberRoots[h.TargetTaskId]).ToList();
                if (held.Count == 0)
                    break;
                foreach (var group in held)
                    refused[group.Key] = new(string.Join(",", group.Select(h => h.Entry).Distinct().Order(StringComparer.Ordinal)), false);
            }

            var going = memberRoots.Where(p => !refused.ContainsKey(p.Value)).ToDictionary(p => p.Key, p => p.Value);
            var trees = going.Count == 0 ? [] : await TaskTreeArchive.ReadAsync(db, steps, going, token);
            if (trees.Count > 0)
            {
                var archives = await TaskTreeArchive.WriteAsync(db, trees, batch.InventoryVersion, batch.Now, token);
                await WriteWorkerTaskEndsAsync(trees.SelectMany(t => WorkerEnds(t.RootTaskId, t.Rows)), backfill: false, token);
                var ids = archives.Values.ToArray();
                await db.TaskRetentionArchives.Where(a => ids.Contains(a.Id))
                    .ExecuteUpdateAsync(u => u.SetProperty(a => a.WorkerEndsRecorded, true), token);
                await DeleteArchivedAsync(steps, trees, going, token);
            }
            await RemoveMarksAsync(token);
            await tx.CommitAsync(token);
            return Result(TaskRetentionBatchStatus.Committed, null, trees, going.Count);
        }
        catch (Exception e) when (Postgres(e)?.SqlState is PostgresErrorCodes.LockNotAvailable or PostgresErrorCodes.DeadlockDetected)
        {
            return Result(TaskRetentionBatchStatus.GaveWay, Postgres(e)!.SqlState);
        }
        catch (Exception e) when (Postgres(e)?.SqlState == PostgresErrorCodes.QueryCanceled
            || (e is OperationCanceledException && !ct.IsCancellationRequested))
        {
            return Result(TaskRetentionBatchStatus.TimedOut, Postgres(e)?.SqlState ?? "transaction time limit");
        }
        catch (Exception e) when (Postgres(e)?.SqlState == PostgresErrorCodes.ForeignKeyViolation)
        {
            return Result(TaskRetentionBatchStatus.ConstraintRefused, Postgres(e)!.ConstraintName);
        }
        catch (TaskTreeArchiveMismatchException e)
        {
            return Result(TaskRetentionBatchStatus.Mismatch, e.Message);
        }

        async Task RemoveMarksAsync(CancellationToken token)
        {
            var removed = refused.Where(p => p.Value.RemoveMark).Select(p => p.Key).ToArray();
            if (removed.Length > 0)
                await db.TaskRetentionMarks.Where(m => removed.Contains(m.RootTaskId)).ExecuteDeleteAsync(token);
        }
    }

    /// <summary>Rows and bytes of row text each tree's archive would hold, every planned row locked.</summary>
    private async Task<Dictionary<Guid, (int Rows, long Bytes)>> TreeSizesAsync(IReadOnlyList<TaskTreeDeleteStep> steps,
        Dictionary<Guid, Guid> memberRoots, CancellationToken ct)
    {
        var sizes = new Dictionary<Guid, (int Rows, long Bytes)>();
        var roots = memberRoots.Values.Distinct().ToArray();
        foreach (var step in steps)
        {
            var rows = await db.Database.SqlQueryRaw<TreeSize>(step.SizeSql, TaskTreeArchive.Parameters(memberRoots.Keys, roots))
                .ToListAsync(ct);
            foreach (var row in rows)
            {
                if (row.Member is not Guid member || !memberRoots.TryGetValue(member, out var root))
                    continue;
                var (count, bytes) = sizes.GetValueOrDefault(root);
                sizes[root] = (count + row.Rows, bytes + row.Bytes);
            }
        }
        return sizes;
    }

    /// <summary>The PostgreSQL error under an exception; EF's execution strategy wraps it.</summary>
    public bool IsTaskRetentionConnectionFault(Exception error)
    {
        for (Exception? e = error; e is not null; e = e.InnerException)
        {
            if (e is NpgsqlException { IsTransient: true } or System.IO.IOException or System.Net.Sockets.SocketException or TimeoutException)
                return true;
        }
        return false;
    }

    public async Task<List<TaskRetentionCommittedRoot>> ReadTaskRetentionCommittedRootsAsync(IReadOnlyCollection<Guid> roots,
        DateTime archivedAt, CancellationToken ct)
    {
        var chosen = roots.Distinct().ToArray();
        if (chosen.Length == 0)
            return [];
        return await db.TaskRetentionArchives.AsNoTracking()
            .Where(a => chosen.Contains(a.RootTaskId) && a.ArchivedAt == archivedAt && !db.AgentTasks.Any(t => t.Id == a.RootTaskId))
            .Select(a => new TaskRetentionCommittedRoot(a.RootTaskId, a.Rows, a.Payload.Length))
            .ToListAsync(ct);
    }

    private static PostgresException? Postgres(Exception? e)
    {
        for (; e is not null; e = e.InnerException)
        {
            if (e is PostgresException postgres)
                return postgres;
        }
        return null;
    }

    /// <summary>
    /// Runs every step for the archived trees. Before a step, nothing may be left that a database cascade from its rows would delete
    /// (the archive would not hold it); what the step returns must hash like the archive, tree by tree; afterwards no step selects
    /// anything.
    /// </summary>
    private async Task DeleteArchivedAsync(IReadOnlyList<TaskTreeDeleteStep> steps, List<TaskTreeArchiveContent> trees,
        Dictionary<Guid, Guid> going, CancellationToken ct)
    {
        var manifests = trees.ToDictionary(t => t.RootTaskId, t => t.Manifest());
        var roots = manifests.Keys.ToArray();
        foreach (var step in steps)
        {
            if (step.CascadeSql is { } cascade)
            {
                var would = await db.Database.SqlQueryRaw<int>(cascade, TaskTreeArchive.Parameters(going.Keys, roots)).SingleAsync(ct);
                if (would != 0)
                    throw new TaskTreeArchiveMismatchException(
                        $"Task retention step {step.Name} would cascade to {would} row(s) no step removed.");
            }
            var changed = roots.ToDictionary(r => r, _ => new List<string>());
            while (true)
            {
                var rows = await db.Database.SqlQueryRaw<ChangedRow>(step.WriteSql, TaskTreeArchive.Parameters(going.Keys, roots))
                    .ToListAsync(ct);
                foreach (var row in rows)
                {
                    if (row.Member is not Guid member || !going.TryGetValue(member, out var root))
                        throw new TaskTreeArchiveMismatchException($"Task retention step {step.Name} changed a row of no archived tree.");
                    changed[root].Add(row.Row);
                }
                if (step.LeafColumn is null || rows.Count == 0)
                    break;
            }
            foreach (var root in roots)
            {
                var done = TaskTreeArchive.Entry(changed[root]);
                var archived = manifests[root][step.Name];
                if (done != archived)
                    throw new TaskTreeArchiveMismatchException(
                        $"Task retention step {step.Name} of tree {root} changed {done.Rows} row(s); the archive holds {archived.Rows} with another hash.");
            }
        }
        foreach (var step in steps)
        {
            var left = await db.Database.SqlQueryRaw<int>(step.CountSql, TaskTreeArchive.Parameters(going.Keys, roots)).SingleAsync(ct);
            if (left != 0)
                throw new TaskTreeArchiveMismatchException($"Task retention step {step.Name} still selects {left} row(s) after the delete.");
        }
    }

    private sealed record CatalogKey(string Dependent, string Column, string Principal, string Action);

    public async Task<List<string>> ReadTaskRetentionUnplannedCascadesAsync(CancellationToken ct)
    {
        var (steps, _) = Plan();
        var known = TaskTreeDeletePlan.DatabaseResolvedKeys(db.Model, steps);
        var tables = steps.Where(s => s.Kind == TaskTreeDeleteKind.Delete).Select(s => s.Table).Distinct().ToArray();
        var keys = await db.Database.SqlQueryRaw<CatalogKey>("""
            SELECT dc.relname::text AS "Dependent", a.attname::text AS "Column", pc.relname::text AS "Principal",
                con.confdeltype::text AS "Action"
            FROM pg_constraint con
            JOIN pg_class pc ON pc.oid = con.confrelid
            JOIN pg_namespace n ON n.oid = pc.relnamespace
            JOIN pg_class dc ON dc.oid = con.conrelid
            JOIN pg_attribute a ON a.attrelid = con.conrelid AND a.attnum = con.conkey[1]
            WHERE con.contype = 'f' AND n.nspname = current_schema() AND pc.relname = ANY(@tables) AND con.confdeltype IN ('c', 'n', 'd')
            ORDER BY 1, 2
            """, new NpgsqlParameter("tables", tables)).ToListAsync(ct);
        return keys.Where(k => !known.Contains($"{k.Dependent}.{k.Column}"))
            .Select(k => $"{k.Dependent}.{k.Column} ({(k.Action == "c" ? "cascade" : k.Action == "n" ? "set null" : "set default")} from {k.Principal})")
            .ToList();
    }

    public Task SetTaskRetentionDeleteRefusalAsync(Guid root, string refusal, CancellationToken ct)
    {
        var value = refusal.Length <= 200 ? refusal : refusal[..200];
        return db.TaskRetentionMarks.Where(m => m.RootTaskId == root)
            .ExecuteUpdateAsync(m => m.SetProperty(x => x.DeleteRefusal, value), ct);
    }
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
