using System.Diagnostics;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Settings;
using Microsoft.Extensions.Logging;

namespace Antiphon.Server.Application.Services;

/// <summary>
/// CARD-2896 S4. Bringing a deleted task tree back from its archive, listing the archives, and the archives' own retention. A
/// restore never comes from a sweep: only the operator command asks for one. The archive pass deletes archives older than
/// <see cref="RetentionSettings.TaskRetentionArchiveDays"/> (counted from the restore once restored) in mode Delete only; DryRun and
/// Mark count them; Off does nothing.
/// </summary>
public sealed partial class DataRetentionService
{
    /// <summary>The tree was restored less than one task window ago: it waits a whole window again before a mark.</summary>
    public const string TaskRetentionRestored = "restored";

    private const int TaskArchiveDeleteChunk = 200;

    public const int TaskArchiveListLimit = 1000;

    private bool TaskArchivePassEnabled =>
        _settings.TaskRetentionMode != TaskRetentionMode.Off && _settings.TaskRetentionArchiveDays > 0;

    public async Task<TaskRetentionRestoreResult> RestoreTaskTreeAsync(Guid root, Guid? archive, bool dryRun, bool again, string restoredBy,
        CancellationToken ct)
    {
        var by = string.IsNullOrWhiteSpace(restoredBy) ? "operator" : restoredBy.Trim();
        using var commandTimeout = _store.UseTaskRetentionCommandTimeout(
            _settings.TaskRetentionCommandSeconds > 0 ? _settings.TaskRetentionCommandSeconds : 300);
        var result = await _store.RestoreTaskRetentionArchiveAsync(new(root, archive, dryRun, again, by, UtcNow()), ct);
        // Ids, counts and the refusal only: the archive holds message texts.
        _logger.LogInformation(
            "Task retention restore of tree {RootTaskId} from archive {ArchiveId}: {Status}{DryRun}, {Rows} row(s) inserted, {SetBack} value(s) set back, {LeftOut} row(s) left out and {Cleared} link(s) cleared for targets that are gone{Detail}",
            root, result.ArchiveId, result.Status, dryRun ? " (dry run)" : "",
            result.Steps.Where(s => s.Kind == "insert").Sum(s => s.Restored), result.Steps.Where(s => s.Kind == "set-back").Sum(s => s.Restored),
            result.Adjustments.Where(a => a.Action == "left-out").Sum(a => a.Rows),
            result.Adjustments.Where(a => a.Action == "cleared").Sum(a => a.Rows),
            result.Detail is null ? "" : $": {result.Detail}");
        return result;
    }

    public Task<List<TaskRetentionArchiveSummary>> ListTaskArchivesAsync(Guid? root, int limit, CancellationToken ct) =>
        _store.ListTaskRetentionArchivesAsync(root, limit is > 0 and <= TaskArchiveListLimit ? limit : 100, ct);

    /// <summary>
    /// The archive retention pass. <paramref name="execute"/> null: the sweep (deletes in mode Delete only). False: a dry run that
    /// lists what would go. True: the operator's explicit delete, refused while the mode is Off. Days of zero or less keep everything.
    /// </summary>
    public async Task<TaskRetentionArchiveReport> RunTaskArchivePassAsync(bool? execute, CancellationToken ct)
    {
        var started = Stopwatch.GetTimestamp();
        var mode = _settings.TaskRetentionMode;
        var days = _settings.TaskRetentionArchiveDays;
        if (days <= 0)
            return TaskRetentionArchiveReport.Skipped(mode, days, "Retention:TaskRetentionArchiveDays keeps archives without end");
        if (mode == TaskRetentionMode.Off)
            return TaskRetentionArchiveReport.Skipped(mode, days, "Retention:TaskRetentionMode is Off");

        var deletes = execute ?? mode == TaskRetentionMode.Delete;
        var now = UtcNow();
        var before = now.AddDays(-days);
        // D-3: a restore protects its tree for a whole TaskRetentionDays window (the mark pass reads it from the archive), so the
        // archive stays at least that long after its restore.
        var restoredBefore = _settings.TaskRetentionDays > 0 ? now.AddDays(-_settings.TaskRetentionDays) : now;
        var budget = TimeSpan.FromSeconds(_settings.TaskRetentionSweepSeconds > 0 ? _settings.TaskRetentionSweepSeconds : 120);
        var expired = await _store.ReadExpiredTaskRetentionArchivesAsync(before, restoredBefore, TaskArchiveListLimit, ct);
        var deleted = 0;
        bool budgetSpent = false, stoppedByMode = false;
        if (deletes)
        {
            foreach (var chunk in expired.Chunk(TaskArchiveDeleteChunk))
            {
                if (UtcNow() - now > budget)
                {
                    budgetSpent = true;
                    break;
                }
                var live = _liveSettings.Value;
                if (live.TaskRetentionMode == TaskRetentionMode.Off || live.TaskRetentionArchiveDays <= 0
                    || (execute is null && live.TaskRetentionMode != TaskRetentionMode.Delete))
                {
                    stoppedByMode = true;
                    break;
                }
                deleted += await _store.DeleteTaskRetentionArchivesAsync(chunk.Select(a => a.Id).ToList(), before, restoredBefore, ct);
            }
        }
        var report = new TaskRetentionArchiveReport(mode, days, before, expired.Count, deleted, !deletes, expired,
            (long)Stopwatch.GetElapsedTime(started).TotalMilliseconds, budgetSpent, stoppedByMode, null);
        _logger.LogInformation(
            "Task retention archives {Mode}: {Expired} older than {Days} day(s), {Deleted} deleted{DryRun}{Stopped}",
            mode, expired.Count, days, deleted, deletes ? "" : " (counted only)",
            budgetSpent ? ", time budget spent" : stoppedByMode ? ", stopped by the live mode" : "");
        return report;
    }
}

/// <summary>
/// CARD-2896 S4. One archive retention pass. <see cref="Archives"/> are those older than <see cref="Before"/> (at most 1000, oldest
/// first): what went, or with <see cref="CountedOnly"/> what would go.
/// </summary>
public sealed record TaskRetentionArchiveReport(TaskRetentionMode Mode, int Days, DateTime? Before, int Expired, int Deleted, bool CountedOnly,
    IReadOnlyList<TaskRetentionArchiveSummary> Archives, long ElapsedMilliseconds, bool BudgetSpent, bool StoppedByMode, string? SkipReason)
{
    public static TaskRetentionArchiveReport Skipped(TaskRetentionMode mode, int days, string reason) =>
        new(mode, days, null, 0, 0, true, [], 0, false, false, reason);
}
