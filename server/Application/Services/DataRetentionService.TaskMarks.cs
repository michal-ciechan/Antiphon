using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;

namespace Antiphon.Server.Application.Services;

/// <summary>
/// CARD-2896 S2. The task retention mark pass. It finds the trees whose newest member is past
/// <see cref="RetentionSettings.TaskRetentionDays"/>, gives every reason that keeps each one, and in mode
/// <see cref="TaskRetentionMode.Mark"/> (and <see cref="TaskRetentionMode.Delete"/>, where the delete pass follows) records a
/// <see cref="TaskRetentionMark"/> with a fingerprint for each tree that nothing keeps.
/// A held tree loses its mark; a changed fingerprint or inventory version restarts the wait. It never deletes.
/// S3: the fingerprint does not see an edit in place (a result, title, note body or event text rewritten on a finished task); no
/// current writer does that to a finished task without also writing a status, attempt, event, note or reference it does see.
/// </summary>
public sealed partial class DataRetentionService
{
    /// <summary>A member of the tree is not finished.</summary>
    public const string TaskRetentionLiveMember = "live_member";
    /// <summary>An outbound channel delivery names a member (the existing <c>LoadOutboundTaskIdsAsync</c> reader).</summary>
    public const string TaskRetentionOutbound = "ChannelOutboundDeliveries";
    /// <summary>The existing task-prune rules keep the tree although no inventory entry does: a gap in the inventory.</summary>
    public const string TaskRetentionLegacyRule = "legacy_rule";

    private const int TaskMarkWriteChunk = 200;

    private bool TaskMarkPassEnabled =>
        _settings.TaskRetentionDays > 0
        && _settings.TaskRetentionMode is TaskRetentionMode.DryRun or TaskRetentionMode.Mark or TaskRetentionMode.Delete;

    private static bool WritesMarks(TaskRetentionMode mode) => mode is TaskRetentionMode.Mark or TaskRetentionMode.Delete;

    /// <summary>
    /// Runs one mark pass in the configured mode. DryRun reads and counts only. Mark writes in transactions of at most
    /// 200 marks, removals first, and stops when <see cref="RetentionSettings.TaskRetentionSweepSeconds"/> (by the time provider) is spent or the live
    /// mode is no longer Mark. The report holds numbers and reason names only, never titles or texts.
    /// </summary>
    public async Task<TaskRetentionMarkReport> RunTaskMarkPassAsync(CancellationToken ct)
    {
        var started = Stopwatch.GetTimestamp();
        var mode = _settings.TaskRetentionMode;
        if (!TaskMarkPassEnabled)
            return TaskRetentionMarkReport.Skipped(mode);

        var budget = TimeSpan.FromSeconds(_settings.TaskRetentionSweepSeconds > 0 ? _settings.TaskRetentionSweepSeconds : 120);
        var grace = TimeSpan.FromDays(Math.Max(0, _settings.TaskRetentionGraceDays));
        var batchSize = _settings.TaskPruneBatchSize > 0 ? _settings.TaskPruneBatchSize : 100;
        var now = UtcNow();
        var cutoff = now.AddDays(-_settings.TaskRetentionDays);

        // S3 review: the whole-table reads outlast the default 30 s command timeout on a slow disk, and without table statistics
        // (after a restore) the reference query plans badly. The time budget covers the writes only.
        using var commandTimeout = _store.UseTaskRetentionCommandTimeout(
            _settings.TaskRetentionCommandSeconds > 0 ? _settings.TaskRetentionCommandSeconds : 300);
        var statistics = await _store.EnsureTaskRetentionStatisticsAsync(ct);
        if (statistics.SkipReason is { } skip)
        {
            _logger.LogWarning("Task retention {Mode} skipped: {Reason}", mode, skip);
            return TaskRetentionMarkReport.Skipped(mode) with { AnalyzedTables = statistics.Analyzed, SkipReason = skip };
        }

        var trees = await _store.ReadTaskRetentionTreesAsync(cutoff, ct);
        var old = trees.Where(t => t.NewestAt < cutoff).ToDictionary(t => t.RootTaskId);
        var reasons = old.Keys.ToDictionary(root => root, _ => new HashSet<string>(StringComparer.Ordinal));
        foreach (var tree in old.Values.Where(t => t.Live))
            reasons[tree.RootTaskId].Add(TaskRetentionLiveMember);
        // S4: a tree put back from its archive waits one whole window from the restore, then the grace, before it can go again.
        foreach (var root in await _store.ReadTaskRetentionRestoredRootsAsync(cutoff, ct))
        {
            if (reasons.TryGetValue(root, out var held))
                held.Add(TaskRetentionRestored);
        }

        var references = await _store.ReadTaskRetentionReferencesAsync(cutoff, ct);
        var outbound = await LoadOutboundTaskIdsAsync(ct);
        var ids = references.Select(r => r.TargetTaskId)
            .Concat(references.Where(r => r.OwnerTaskId is not null).Select(r => r.OwnerTaskId!.Value))
            .Concat(outbound).ToHashSet();
        var roots = await _store.ReadTaskRootsAsync(ids, ct);
        var incoming = AddReferenceReasons(references, outbound, roots, reasons);

        // S3: a row the delete would leave behind still references a row it deletes (a foreign key the database does not resolve).
        foreach (var chunk in reasons.Where(p => p.Value.Count == 0).Select(p => p.Key).Order().Chunk(batchSize))
        {
            var restrict = await _store.ReadTaskRetentionRestrictHoldsAsync(chunk, ct);
            var memberRoots = await _store.ReadTaskRootsAsync(restrict.Select(r => r.TargetTaskId).ToHashSet(), ct);
            foreach (var hold in restrict)
            {
                if (memberRoots.TryGetValue(hold.TargetTaskId, out var root) && reasons.TryGetValue(root, out var held))
                    held.Add(hold.Entry);
            }
        }

        // The existing prune rules stay a floor: a tree they keep but the inventory frees is reported, not marked.
        var free = reasons.Where(p => p.Value.Count == 0).Select(p => p.Key).Order().ToList();
        var eligible = new HashSet<Guid>();
        foreach (var chunk in free.Chunk(batchSize))
            eligible.UnionWith(await _store.ReadEligibleTaskRootsAsync(chunk.ToList(), cutoff, outbound, ct));
        foreach (var root in free.Where(root => !eligible.Contains(root)))
            reasons[root].Add(TaskRetentionLegacyRule);

        var markable = reasons.Where(p => p.Value.Count == 0).Select(p => p.Key).ToList();
        var facts = await _store.ReadTaskRetentionTreeFactsAsync(markable, ct);
        var version = _store.TaskReferenceInventoryVersion;
        var existing = (await _store.ReadTaskRetentionMarksAsync(ct)).ToDictionary(m => m.RootTaskId);

        var upserts = new List<TaskRetentionMark>();
        var fingerprinted = new HashSet<Guid>();
        int added = 0, unchanged = 0, restarted = 0, due = 0;
        long bytes = 0;
        var tasks = 0;
        foreach (var fact in facts)
        {
            fingerprinted.Add(fact.RootTaskId);
            var tree = old[fact.RootTaskId];
            bytes += tree.EstimatedBytes;
            tasks += fact.Members;
            var fingerprint = TaskTreeFingerprint(fact, incoming.GetValueOrDefault(fact.RootTaskId));
            if (existing.TryGetValue(fact.RootTaskId, out var mark))
            {
                if (mark.Fingerprint == fingerprint && mark.InventoryVersion == version)
                {
                    unchanged++;
                    if (TaskRetentionMarkDue(mark, now))
                        due++;
                    continue;
                }
                restarted++;
            }
            else
            {
                added++;
            }
            upserts.Add(new TaskRetentionMark
            {
                RootTaskId = fact.RootTaskId, MarkedAt = now, DeleteAfter = now + grace, Fingerprint = fingerprint,
                InventoryVersion = version, Members = fact.Members, EstimatedBytes = tree.EstimatedBytes,
            });
        }
        var removals = existing.Keys.Where(root => !fingerprinted.Contains(root)).Order().ToList();

        var written = 0;
        bool budgetSpent = false, stoppedByMode = false;
        var readMilliseconds = (long)Stopwatch.GetElapsedTime(started).TotalMilliseconds;
        var writesFrom = UtcNow();
        if (WritesMarks(mode))
        {
            var batches = removals.Chunk(TaskMarkWriteChunk).Select(chunk => (Marks: Array.Empty<TaskRetentionMark>(), Removals: chunk))
                .Concat(upserts.Chunk(TaskMarkWriteChunk).Select(chunk => (Marks: chunk, Removals: Array.Empty<Guid>())));
            foreach (var batch in batches)
            {
                if (UtcNow() - writesFrom > budget)
                {
                    budgetSpent = true;
                    break;
                }
                var live = _liveSettings.Value;
                if (!WritesMarks(live.TaskRetentionMode) || live.TaskRetentionDays <= 0)
                {
                    stoppedByMode = true;
                    break;
                }
                await _store.WriteTaskRetentionMarksAsync(batch.Marks, batch.Removals, ct);
                written += batch.Marks.Length + batch.Removals.Length;
            }
        }

        var counts = reasons.Values.SelectMany(set => set).Distinct(StringComparer.Ordinal)
            .Select(reason => new TaskRetentionReasonCount(reason,
                reasons.Values.Count(set => set.Contains(reason)),
                reasons.Values.Count(set => set.Count == 1 && set.Contains(reason))))
            .OrderByDescending(c => c.Trees).ThenBy(c => c.Reason, StringComparer.Ordinal)
            .ToList();
        var report = new TaskRetentionMarkReport(mode, written,
            CandidateTrees: trees.Count, OldTrees: old.Count, OldTasks: old.Values.Sum(t => t.Members),
            MarkableTrees: fingerprinted.Count, MarkableTasks: tasks, EstimatedBytes: bytes,
            NewMarks: added, UnchangedMarks: unchanged, RestartedMarks: restarted, RemovedMarks: removals.Count, DueMarks: due,
            Reasons: counts, ElapsedMilliseconds: (long)Stopwatch.GetElapsedTime(started).TotalMilliseconds,
            BudgetSpent: budgetSpent, StoppedByMode: stoppedByMode)
        {
            ReadMilliseconds = readMilliseconds, AnalyzedTables = statistics.Analyzed,
        };
        _logger.LogInformation(
            "Task retention {Mode}: {OldTrees} tree(s) with {OldTasks} task(s) past the window, {MarkableTrees} free ({EstimatedBytes} bytes), marks new {NewMarks} restarted {RestartedMarks} removed {RemovedMarks} due {DueMarks}, {Written} row(s) written, {ElapsedMilliseconds} ms (reads {ReadMilliseconds} ms, analyzed {Analyzed}), budget spent {BudgetSpent}, stopped by mode {StoppedByMode}; kept most for {TopReasons}",
            report.Mode, report.OldTrees, report.OldTasks, report.MarkableTrees, report.EstimatedBytes, report.NewMarks,
            report.RestartedMarks, report.RemovedMarks, report.DueMarks, report.Written, report.ElapsedMilliseconds,
            report.ReadMilliseconds, string.Join(",", statistics.Analyzed), report.BudgetSpent, report.StoppedByMode,
            string.Join(", ", counts.Take(5).Select(c => $"{c.Reason}={c.Trees}/{c.AloneTrees}")));
        return report;
    }

    /// <summary>
    /// Adds the reasons <paramref name="references"/> and <paramref name="outbound"/> give to the trees in <paramref name="reasons"/>,
    /// and returns every reference by the root of its target (the fingerprint's incoming edges). <paramref name="roots"/> maps task to
    /// root for every target, owner and outbound id that exists.
    /// </summary>
    private static Dictionary<Guid, List<TaskRetentionReference>> AddReferenceReasons(IEnumerable<TaskRetentionReference> references,
        IEnumerable<Guid> outbound, IReadOnlyDictionary<Guid, Guid> roots, Dictionary<Guid, HashSet<string>> reasons)
    {
        var incoming = new Dictionary<Guid, List<TaskRetentionReference>>();
        foreach (var reference in references)
        {
            // A reference to a task that does not exist keeps nothing.
            if (!roots.TryGetValue(reference.TargetTaskId, out var targetRoot))
                continue;
            if (!incoming.TryGetValue(targetRoot, out var list))
                incoming[targetRoot] = list = [];
            list.Add(reference);
            if (!reasons.TryGetValue(targetRoot, out var held))
                continue;
            // An owner in the same tree goes with it. An owner elsewhere, or one that cannot be found, keeps the target.
            if (reference.OwnerTaskId is not Guid owner || !roots.TryGetValue(owner, out var ownerRoot) || ownerRoot != targetRoot)
                held.Add(reference.Entry);
        }
        foreach (var id in outbound)
        {
            if (roots.TryGetValue(id, out var root) && reasons.TryGetValue(root, out var held))
                held.Add(TaskRetentionOutbound);
        }
        return incoming;
    }

    private static string TaskTreeFingerprint(TaskRetentionTreeFacts facts, List<TaskRetentionReference>? incoming)
    {
        var text = new StringBuilder()
            .Append(facts.Members).Append('|').Append(facts.NewestAt.Ticks).Append('|').Append(facts.Statuses).Append('|')
            .Append(facts.Events).Append('|').Append(facts.NewestEventAt?.Ticks).Append('|')
            .Append(facts.Notes).Append('|').Append(facts.NoteStates).Append('|').Append(facts.NewestEventId).Append('\n');
        foreach (var line in (incoming ?? []).Select(r => $"{r.Entry}>{r.OwnerTaskId}>{r.TargetTaskId}").Order(StringComparer.Ordinal))
            text.Append(line).Append('\n');
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text.ToString()))).ToLowerInvariant();
    }
}

/// <summary>
/// CARD-2896 S2. What one mark pass found. Old trees: every member past the window. Reasons: per reason, the old trees it keeps
/// and those it keeps alone. <see cref="Written"/> is zero in DryRun. Numbers and reason names only. S3: <see cref="ReadMilliseconds"/>
/// is the time before the first write; <see cref="AnalyzedTables"/> had no statistics; <see cref="SkipReason"/> says why nothing ran.
/// </summary>
public sealed record TaskRetentionMarkReport(
    TaskRetentionMode Mode, int Written, int CandidateTrees, int OldTrees, int OldTasks, int MarkableTrees, int MarkableTasks,
    long EstimatedBytes, int NewMarks, int UnchangedMarks, int RestartedMarks, int RemovedMarks, int DueMarks,
    IReadOnlyList<TaskRetentionReasonCount> Reasons, long ElapsedMilliseconds, bool BudgetSpent, bool StoppedByMode)
{
    public long ReadMilliseconds { get; init; }
    public IReadOnlyList<string> AnalyzedTables { get; init; } = [];
    public string? SkipReason { get; init; }

    public static TaskRetentionMarkReport Skipped(TaskRetentionMode mode) =>
        new(mode, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, [], 0, false, false);
}

/// <summary>CARD-2896 S2. Old trees a reason keeps, and how many of them it keeps alone.</summary>
public sealed record TaskRetentionReasonCount(string Reason, int Trees, int AloneTrees);
