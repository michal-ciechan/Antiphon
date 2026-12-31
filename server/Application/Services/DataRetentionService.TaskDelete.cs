using System.Diagnostics;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;

namespace Antiphon.Server.Application.Services;

/// <summary>
/// CARD-2896 S3. The task retention delete pass: in mode <see cref="TaskRetentionMode.Delete"/> it deletes the trees whose mark is
/// due, in transactions of at most <see cref="RetentionSettings.TaskRetentionDeleteBatchTasks"/> tasks (a bigger tree goes alone).
/// Each transaction locks its members, checks every hold again (a hold that came and went between two mark passes left the mark
/// unchanged), compares the fingerprint, archives and deletes. A tree that changed loses its mark; a held one keeps it. A foreign key
/// that refuses a delete although nothing held the tree sends the batch's trees through one by one, and the tree it refuses keeps
/// its mark with the constraint name and is left out until the mark restarts. A batch that gave way, or failed with any other
/// error, goes through one by one as well; a single tree that gives way is named, one that fails is refused for this pass with the
/// error's type, and three such failures in a row end the pass. Every transaction, a retry of a single tree included, first checks
/// the live mode and window and the time budget.
/// </summary>
public sealed partial class DataRetentionService
{
    private bool TaskDeletePassEnabled =>
        _settings.TaskRetentionDays > 0 && _settings.TaskRetentionMode == TaskRetentionMode.Delete;

    public async Task<TaskRetentionDeleteReport> RunTaskDeletePassAsync(CancellationToken ct)
    {
        var started = Stopwatch.GetTimestamp();
        if (!TaskDeletePassEnabled)
            return TaskRetentionDeleteReport.Skipped(_settings.TaskRetentionMode);

        var now = UtcNow();
        var cutoff = now.AddDays(-_settings.TaskRetentionDays);
        var budget = TimeSpan.FromSeconds(_settings.TaskRetentionSweepSeconds > 0 ? _settings.TaskRetentionSweepSeconds : 120);
        var batchTasks = _settings.TaskRetentionDeleteBatchTasks > 0 ? _settings.TaskRetentionDeleteBatchTasks : 50;
        var version = _store.TaskReferenceInventoryVersion;
        using var commandTimeout = _store.UseTaskRetentionCommandTimeout(
            _settings.TaskRetentionCommandSeconds > 0 ? _settings.TaskRetentionCommandSeconds : 300);

        // A database cascade the model does not know would delete rows no archive holds: no deletes until it is planned.
        var unplanned = await _store.ReadTaskRetentionUnplannedCascadesAsync(ct);
        if (unplanned.Count > 0)
        {
            var reason = $"foreign keys resolve on delete outside the plan: {string.Join(", ", unplanned)}";
            _logger.LogWarning("Task retention delete skipped: {SkipReason}", reason);
            return TaskRetentionDeleteReport.Skipped(_settings.TaskRetentionMode) with { SkipReason = reason };
        }

        var marks = (await _store.ReadTaskRetentionMarksAsync(ct))
            .Where(m => m.DeleteAfter <= now && m.InventoryVersion == version && m.DeleteRefusal is null)
            .OrderBy(m => m.DeleteAfter).ThenBy(m => m.RootTaskId)
            .ToDictionary(m => m.RootTaskId);
        var batches = new List<List<Guid>>();
        foreach (var mark in marks.Values)
        {
            if (batches.Count == 0 || batches[^1].Sum(root => marks[root].Members) + mark.Members > batchTasks)
                batches.Add([]);
            batches[^1].Add(mark.RootTaskId);
        }

        var tally = new DeleteTally();
        var failedInRow = 0;
        var waiting = new Queue<List<Guid>>(batches);
        while (waiting.TryDequeue(out var batch))
        {
            if (UtcNow() - now > budget)
            {
                tally.BudgetSpent = true;
                break;
            }
            var live = _liveSettings.Value;
            if (live.TaskRetentionMode != TaskRetentionMode.Delete || live.TaskRetentionDays <= 0)
            {
                tally.StoppedByMode = true;
                break;
            }
            var result = await DeleteBatchAsync(batch, marks, cutoff, now, version, tally, ct);
            failedInRow = result.Status == TaskRetentionBatchStatus.Failed && batch.Count == 1 ? failedInRow + 1 : 0;
            // Trees past the transaction's byte limit go in a transaction of their own later in this pass.
            var full = result.Refused.Where(p => p.Value.Reason == TaskRetentionRefusal.BatchFull).Select(p => p.Key).ToList();
            if (full.Count > 0)
                waiting.Enqueue(full);
            if (result.Status is not (TaskRetentionBatchStatus.ConstraintRefused or TaskRetentionBatchStatus.Mismatch
                or TaskRetentionBatchStatus.Failed or TaskRetentionBatchStatus.GaveWay))
                continue;
            if (batch.Count > 1)
            {
                // One bad or held tree must not hold the others back: each goes alone, through the same checks as any batch.
                foreach (var root in batch)
                    waiting.Enqueue([root]);
                continue;
            }
            if (result.Status == TaskRetentionBatchStatus.GaveWay)
                tally.GaveWayRoots.Add(batch[0]);
            else
                await RefuseAloneAsync(batch[0], result, tally, ct);
            if (failedInRow >= 3)
            {
                // The database itself is likely the problem: the next sweep tries again.
                tally.StoppedByErrors = true;
                break;
            }
        }

        var report = tally.Report(_settings.TaskRetentionMode, marks.Count, (long)Stopwatch.GetElapsedTime(started).TotalMilliseconds);
        _logger.LogInformation(
            "Task retention delete: {DueMarks} due mark(s), {Batches} transaction(s), deleted {DeletedTrees} tree(s) with {DeletedTasks} task(s) and {Rows} row(s) ({ArchiveBytes} archived bytes), kept {Kept}, marks removed {RemovedMarks}, gave way {GaveWay} (trees {GaveWayRoots}), timed out {TimedOut}, refused {Refusals}, {ElapsedMilliseconds} ms, longest lock {LockedMilliseconds} ms, budget spent {BudgetSpent}, stopped by mode {StoppedByMode}, stopped by errors {StoppedByErrors}",
            report.DueMarks, report.Batches, report.DeletedTrees, report.DeletedTasks, report.Rows, report.ArchiveBytes,
            string.Join(", ", report.Kept.Select(k => $"{k.Reason}={k.Trees}")), report.RemovedMarks, report.GaveWay,
            string.Join(", ", report.GaveWayRoots), report.TimedOut, report.Refusals.Count, report.ElapsedMilliseconds,
            report.LockedMilliseconds.DefaultIfEmpty().Max(), report.BudgetSpent, report.StoppedByMode, report.StoppedByErrors);
        return report;
    }

    private async Task<TaskRetentionDeleteBatchResult> DeleteBatchAsync(List<Guid> roots, Dictionary<Guid, TaskRetentionMark> marks,
        DateTime cutoff, DateTime now, string version, DeleteTally tally, CancellationToken ct)
    {
        var batch = new TaskRetentionDeleteBatch(roots, cutoff, now,
            TimeSpan.FromMilliseconds(_settings.TaskRetentionLockTimeoutMilliseconds > 0 ? _settings.TaskRetentionLockTimeoutMilliseconds : 500),
            TimeSpan.FromSeconds(_settings.TaskRetentionTransactionSeconds > 0 ? _settings.TaskRetentionTransactionSeconds : 10),
            _settings.TaskRetentionMaxTreeRows > 0 ? _settings.TaskRetentionMaxTreeRows : 20_000,
            _settings.TaskRetentionMaxTreeBytes > 0 ? _settings.TaskRetentionMaxTreeBytes : 16L * 1024 * 1024,
            version)
        {
            MaxBatchBytes = _settings.TaskRetentionMaxBatchBytes > 0 ? _settings.TaskRetentionMaxBatchBytes : 8L * 1024 * 1024,
        };
        var started = Stopwatch.GetTimestamp();
        TaskRetentionDeleteBatchResult result;
        try
        {
            result = await _store.DeleteTaskRetentionBatchAsync(batch, (fresh, token) => FreshCheckAsync(fresh, marks, cutoff, token), ct);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            // Any other error rolled the transaction back. Only the exception's type chain is kept: no message, no row content.
            result = new(TaskRetentionBatchStatus.Failed, ExceptionTypeChain(ex), [], 0, 0, 0, new Dictionary<Guid, TaskRetentionRefusal>(),
                (long)Stopwatch.GetElapsedTime(started).TotalMilliseconds);
        }
        if (result.Status != TaskRetentionBatchStatus.Committed)
            _work.Discard();
        tally.Add(result);
        return result;
    }

    /// <summary>
    /// The fresh check inside the delete transaction: every reason the mark pass gives (references and holds read for the batch,
    /// outbound deliveries, the legacy floor) and an unchanged fingerprint. A held tree keeps its mark; a changed one loses it.
    /// </summary>
    private async Task<IReadOnlyDictionary<Guid, TaskRetentionRefusal>> FreshCheckAsync(TaskRetentionFreshBatch fresh,
        Dictionary<Guid, TaskRetentionMark> marks, DateTime cutoff, CancellationToken ct)
    {
        var batchRoots = fresh.MemberRoots.Values.Distinct().ToList();
        var reasons = batchRoots.ToDictionary(root => root, _ => new HashSet<string>(StringComparer.Ordinal));
        var outbound = await LoadOutboundTaskIdsAsync(ct);
        var others = fresh.References.Where(r => r.OwnerTaskId is not null).Select(r => r.OwnerTaskId!.Value)
            .Concat(outbound).Where(id => !fresh.MemberRoots.ContainsKey(id)).ToHashSet();
        var roots = new Dictionary<Guid, Guid>(await _store.ReadTaskRootsAsync(others, ct));
        foreach (var (member, root) in fresh.MemberRoots)
            roots[member] = root;
        var incoming = AddReferenceReasons(fresh.References, outbound, roots, reasons);

        var free = reasons.Where(p => p.Value.Count == 0).Select(p => p.Key).Order().ToList();
        var eligible = (await _store.ReadEligibleTaskRootsAsync(free, cutoff, outbound, ct)).ToHashSet();
        foreach (var root in free.Where(root => !eligible.Contains(root)))
            reasons[root].Add(TaskRetentionLegacyRule);

        var facts = fresh.Facts.ToDictionary(f => f.RootTaskId);
        var refused = new Dictionary<Guid, TaskRetentionRefusal>();
        foreach (var (root, held) in reasons)
        {
            if (held.Count > 0)
                refused[root] = new(string.Join(",", held.Order(StringComparer.Ordinal)), false);
            else if (!facts.TryGetValue(root, out var fact)
                || TaskTreeFingerprint(fact, incoming.GetValueOrDefault(root)) != marks[root].Fingerprint)
                refused[root] = new(TaskRetentionRefusal.Changed, true);
        }
        return refused;
    }

    /// <summary>
    /// A single tree whose delete failed: 23503 keeps the mark with the constraint (left out until the mark restarts); a mismatch
    /// removes it; any other error leaves the mark as it is, so the next sweep tries again (a killed connection must not keep a tree).
    /// </summary>
    private async Task RefuseAloneAsync(Guid root, TaskRetentionDeleteBatchResult result, DeleteTally tally, CancellationToken ct)
    {
        var detail = result.Detail ?? "";
        if (result.Status == TaskRetentionBatchStatus.ConstraintRefused)
            await _store.SetTaskRetentionDeleteRefusalAsync(root, detail, ct);
        else if (result.Status == TaskRetentionBatchStatus.Mismatch)
        {
            await _store.WriteTaskRetentionMarksAsync([], [root], ct);
            tally.RemovedMarks++;
        }
        tally.Refusals.Add(new TaskRetentionDeleteRefusal(root, result.Status, detail));
        _logger.LogWarning("Task retention delete refused tree {RootTaskId}: {Status} {Detail}", root, result.Status, detail);
    }

    private sealed class DeleteTally
    {
        public int Batches, DeletedTrees, DeletedTasks, Rows, GaveWay, TimedOut, RemovedMarks;
        public long ArchiveBytes;
        public bool BudgetSpent, StoppedByMode, StoppedByErrors;
        public readonly List<Guid> GaveWayRoots = [];
        public readonly List<long> BatchMilliseconds = [];
        public readonly List<long> CheckMilliseconds = [];
        public readonly List<long> LockedMilliseconds = [];
        public readonly List<TaskRetentionDeleteRefusal> Refusals = [];
        private readonly Dictionary<Guid, string> kept = [];

        public void Add(TaskRetentionDeleteBatchResult result)
        {
            Batches++;
            BatchMilliseconds.Add(result.Milliseconds);
            CheckMilliseconds.Add(result.CheckMilliseconds);
            LockedMilliseconds.Add(result.LockedMilliseconds);
            switch (result.Status)
            {
                case TaskRetentionBatchStatus.GaveWay: GaveWay++; return;
                case TaskRetentionBatchStatus.TimedOut: TimedOut++; return;
                case TaskRetentionBatchStatus.Committed: break;
                default: return;
            }
            DeletedTrees += result.DeletedRoots.Count;
            DeletedTasks += result.DeletedTasks;
            Rows += result.Rows;
            ArchiveBytes += result.ArchiveBytes;
            foreach (var (root, refusal) in result.Refused)
            {
                if (refusal.Reason == TaskRetentionRefusal.BatchFull)
                    continue;
                kept[root] = refusal.Reason;
                if (refusal.RemoveMark)
                    RemovedMarks++;
            }
        }

        public TaskRetentionDeleteReport Report(TaskRetentionMode mode, int due, long elapsed) =>
            new(mode, due, Batches, DeletedTrees, DeletedTasks, Rows, ArchiveBytes, GaveWay, TimedOut, RemovedMarks,
                kept.Values.SelectMany(r => r.Split(',')).GroupBy(r => r, StringComparer.Ordinal)
                    .Select(g => new TaskRetentionReasonCount(g.Key, g.Count(), kept.Values.Count(v => v == g.Key)))
                    .OrderByDescending(c => c.Trees).ThenBy(c => c.Reason, StringComparer.Ordinal).ToList(),
                Refusals, BatchMilliseconds, elapsed, BudgetSpent, StoppedByMode)
            {
                CheckMilliseconds = CheckMilliseconds,
                LockedMilliseconds = LockedMilliseconds,
                GaveWayRoots = GaveWayRoots,
                StoppedByErrors = StoppedByErrors,
            };
    }
}

/// <summary>CARD-2896 S3. A tree whose delete failed after its fresh check passed. <see cref="Detail"/>: the constraint or the steps.</summary>
public sealed record TaskRetentionDeleteRefusal(Guid RootTaskId, TaskRetentionBatchStatus Status, string Detail);

/// <summary>
/// CARD-2896 S3. What one delete pass did. <see cref="Kept"/>: per reason, the due trees it kept (fingerprint_changed and gone remove
/// the mark). Numbers, reason names, ids and constraint names only.
/// </summary>
public sealed record TaskRetentionDeleteReport(
    TaskRetentionMode Mode, int DueMarks, int Batches, int DeletedTrees, int DeletedTasks, int Rows, long ArchiveBytes, int GaveWay,
    int TimedOut, int RemovedMarks, IReadOnlyList<TaskRetentionReasonCount> Kept, IReadOnlyList<TaskRetentionDeleteRefusal> Refusals,
    IReadOnlyList<long> BatchMilliseconds, long ElapsedMilliseconds, bool BudgetSpent, bool StoppedByMode)
{
    /// <summary>Per transaction: the wide check before the locks, in milliseconds.</summary>
    public IReadOnlyList<long> CheckMilliseconds { get; init; } = [];

    /// <summary>Per transaction: from the member locks to commit or rollback, the longest a writer touching the batch waited.</summary>
    public IReadOnlyList<long> LockedMilliseconds { get; init; } = [];

    /// <summary>The root ids of the single trees that gave way to a writer (their batch was tried tree by tree first).</summary>
    public IReadOnlyList<Guid> GaveWayRoots { get; init; } = [];

    /// <summary>Three single trees in a row failed with an unexpected error, so the pass stopped; the next sweep tries again.</summary>
    public bool StoppedByErrors { get; init; }

    /// <summary>Why the pass did not run although its mode is on (null: it ran, or its mode is off).</summary>
    public string? SkipReason { get; init; }

    public static TaskRetentionDeleteReport Skipped(TaskRetentionMode mode) =>
        new(mode, 0, 0, 0, 0, 0, 0, 0, 0, 0, [], [], [], 0, false, false);
}
