using System.Globalization;
using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Agents.SessionRunner;
using Antiphon.SessionRunner.Contracts;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;

namespace Antiphon.Server.Application.Services;

public sealed partial class AttentionService
{
    private async Task<List<AttentionItemDto>> BuildWorkspaceSlotPoolItemsAsync(CancellationToken ct)
    {
        if (_runnerDirectory is null) return [];

        var items = new List<AttentionItemDto>();
        foreach (var runnerId in _runnerDirectory.KnownRunnerIds)
        {
            // Remote descriptors are local snapshots. Describing the desktop would probe it.
            if (RunnerRequestIntent.IsDesktopBinding(runnerId)) continue;
            try
            {
                var runner = await _runnerDirectory.DescribeAsync(runnerId, ct);
                if (runner?.WorkspaceSlotPool is not { Degraded: true } pool) continue;

                var cause = pool.ShortfallBytes is long shortfall
                    ? $" · below disk floor by {shortfall.ToString("N0", CultureInfo.InvariantCulture)} B"
                    : "";
                if (pool.OriginFailure is { Length: > 0 } origin) cause += " · " + origin;
                var impact = pool.BlocksNewLeases ? "New slot leases blocked" : "Origin refresh failed · leases require a successful task branch fetch";
                items.Add(new AttentionItemDto(
                    AttentionKind.WorkspaceSlotPoolDegraded, AlertSeverity.Warning,
                    null, null, null, null,
                    $"Runner {runnerId} workspace pool degraded",
                    $"{impact} · {pool.OpenQuarantines} open quarantines, limit {pool.MaxQuarantinedDirectories}{cause}.",
                    WorkspaceSlotCodes.PoolDegraded, null, null, [],
                    ConditionKey: $"workspace-slot-pool-degraded:{runnerId}"));
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                _logger.LogDebug(ex, "Workspace pool observation unavailable for runner {RunnerId}", runnerId);
            }
        }
        return items;
    }

    private static List<AttentionItemDto> BuildRunnerUnavailableItems(RunnerAlarmSnapshot? snapshot)
    {
        var episodes = snapshot?.Episodes;
        if (episodes is null) return [];

        // Repeated failed recoveries appear on the existing row immediately.
        // RaisedAt still controls the normal grace for notifying pinned callers.
        return episodes.Where(episode => episode.RaisedAt is not null || episode.FailedRecoveries >= 2)
            .Select(episode => new AttentionItemDto(
                AttentionKind.RunnerUnavailable, AlertSeverity.Error,
                null, null, null, null,
                $"Runner {episode.DisplayName} unavailable",
                episode.RaisedAt is null
                    ? $"{episode.FailedRecoveries} consecutive recovery attempts failed ({episode.LastReason ?? "unknown"})."
                    : $"{episode.PinnedOpenTasks} open task(s), {episode.LiveSessions} live session(s) pinned to an ineligible runner.",
                $"runner={episode.RunnerId}; downSince={episode.DownSince:O}; "
                    + $"lastReason={episode.LastReason ?? "unknown"}; "
                    + $"notified={episode.NotifiedSessionIds.Count}",
                episode.DownSince.UtcDateTime, null, [AttentionAction.OpenDrawer],
                ConditionKey: $"runner-unavailable:{episode.RunnerId}"))
            .ToList();
    }

    private IEnumerable<AttentionItemDto> BuildWorkspaceSlotTransitionItems()
    {
        foreach (var (runnerId, storeId, slot) in _runnerDirectory?.LiveWorkspaceSlotTransitions() ?? [])
        {
            yield return new AttentionItemDto(
                AttentionKind.WorkspaceSlotTransitionStuck, AlertSeverity.Warning,
                null, null, null, null,
                $"Workspace slot {slot.SlotId} delayed on {runnerId}",
                $"{slot.State} for {slot.AgeSeconds} seconds since {slot.SinceUtc:O}.",
                $"Runner {runnerId}, store {storeId:D}, generation {slot.Generation}",
                slot.SinceUtc.UtcDateTime, null, [],
                ConditionKey: $"workspace-slot-transition:{runnerId}:{storeId:N}:{slot.SlotId}:{slot.Generation}");
        }
    }

    private static List<AttentionItemDto> BuildJournalStaleItems(RunnerAlarmSnapshot? snapshot)
    {
        var findings = snapshot?.Journals;
        if (findings is null) return [];

        var items = new List<AttentionItemDto>();
        foreach (var finding in findings.Where(finding => finding.StaleCount >= 1))
        {
            var stale = finding.Records.Where(record => record.Stale)
                .OrderBy(record => record.WrittenAt).ToList();
            var oldestAge = stale.Count > 0
                ? stale[0].Age.TotalMinutes.ToString("0.#", CultureInfo.InvariantCulture)
                : "unknown";
            var states = string.Join(", ", stale.Select(record => record.State).Distinct());
            var commonKey = Path.TrimEndingDirectorySeparator(Path.GetFullPath(finding.CommonDirectory));
            var command = $"scripts/antiphon recover-repository-children --repository {finding.Repository}";
            var evidence = new List<string>
            {
                $"common={commonKey}; records:",
                $"Recovery: run {command} first (preview), then {command} --execute --confirm-descendants-exited after confirming the descendants exited. Unknown or malformed records are retained by the command and need inspection.",
            };
            evidence.AddRange(finding.Records.OrderBy(record => record.WrittenAt).Select(record =>
                $"file={record.File}; state={record.State}; "
                    + $"ageSeconds={record.Age.TotalSeconds.ToString("F0", CultureInfo.InvariantCulture)}; "
                    + $"pid={record.ProcessId?.ToString(CultureInfo.InvariantCulture) ?? "unknown"}; "
                    + $"writtenAt={record.WrittenAt:O}"));
            items.Add(new AttentionItemDto(
                AttentionKind.RepositoryChildJournalStale, AlertSeverity.Error,
                null, null, null, null,
                $"Repository fenced: {finding.Repository}",
                $"{finding.StaleCount} stale child-journal record(s) ({states}) fence every land and dispatch here; oldest {oldestAge} min.",
                string.Join("\n", evidence),
                stale.Count > 0 ? stale[0].WrittenAt.UtcDateTime : finding.InspectedAt.UtcDateTime,
                null, [AttentionAction.OpenDrawer],
                ConditionKey: $"journal-stale:{commonKey}"));
        }
        return items;
    }

    /// <summary>
    /// CARD-1677 S3 (plan §3.6): one Warning per allow-listed runner whose configured worktree volume
    /// is at or above <see cref="WorkspaceDiskAlarmSettings.UsedPercent"/> used in a fresh sample.
    /// Computed per read from the host-stats cache, so a recovered volume clears its row and the key
    /// keeps one row per runner. Report only: nothing here deletes anything. CARD-1794: free space under
    /// <see cref="WorkspaceDiskAlarmSettings.MinFreeGiB"/> raises the same row as an Error, even below the percentage.
    /// </summary>
    private List<AttentionItemDto> BuildWorkspaceDiskLowItems(DateTimeOffset now)
    {
        var settings = _workspaceDiskAlarm;
        if (!settings.Enabled || _hostStats is null) return [];

        var items = new List<AttentionItemDto>();
        var retention = WorkspaceRetentionMode(_configuration);
        foreach (var runnerId in settings.Runners.Keys.Order(StringComparer.Ordinal))
        {
            var reading = WorkspaceDiskPressure.Read(_hostStats, settings, runnerId, now, out var unreadable);
            var root = settings.Runners[runnerId];
            if (unreadable)
            {
                items.Add(new AttentionItemDto(
                    AttentionKind.WorkspaceDiskLow, AlertSeverity.Warning,
                    null, null, null, null,
                    $"Runner {runnerId} disk free space unreadable",
                    $"Runner {runnerId} has no fresh reading for {root}. "
                        + "The disk alarm cannot see this volume and its dispatch hold is open.",
                    $"runner={runnerId}; path={root}; state=unreadable; sampleFreshMinutes={settings.SampleFreshMinutes}",
                    now.UtcDateTime, null, [AttentionAction.OpenDrawer],
                    ConditionKey: $"workspace-disk-unreadable:{runnerId}"));
                continue;
            }
            if (reading is null || !reading.Warn && !reading.Emergency)
                continue;
            var disk = reading.Disk;
            var volume = disk.Path;
            var underFloor = reading.Emergency;
            // CARD-2639 D-5: the server2 retention mode does not apply to the desktop.
            var desktop = string.Equals(runnerId, RunnerPlatformWire.DesktopId, StringComparison.Ordinal);
            var retentionText = desktop ? "manual on the desktop (CARD-2401)" : retention;
            var retentionEvidence = desktop ? "Manual" : retention;
            var alarmAt = WorkspaceDiskAlarmSettings.IsDriveRoot(root)
                ? $"alarm below {settings.WarnFreeGiB} GiB free"
                : $"alarm at {settings.UsedPercent}% used or below {settings.WarnFreeGiB} GiB free";

            var usedPercent = (int)((Int128)100 * (disk.TotalBytes - disk.FreeBytes) / disk.TotalBytes);
            var freeGiB = (disk.FreeBytes / (double)(1L << 30)).ToString("0.#", CultureInfo.InvariantCulture);
            var totalGiB = (disk.TotalBytes / (double)(1L << 30)).ToString("0.#", CultureInfo.InvariantCulture);
            var minFreeBytes = (long)settings.MinFreeGiB << 30;
            items.Add(new AttentionItemDto(
                AttentionKind.WorkspaceDiskLow, underFloor ? AlertSeverity.Error : AlertSeverity.Warning,
                null, null, null, null,
                underFloor
                    ? $"Runner {runnerId} worktree disk {usedPercent}% used, {freeGiB} GiB free"
                    : $"Runner {runnerId} worktree disk {usedPercent}% used",
                underFloor
                    ? $"{volume} has {freeGiB} GiB free of {totalGiB} GiB, below the {settings.MinFreeGiB} GiB floor. Worktree retention is {retentionText}."
                    : $"{volume} has {freeGiB} GiB free of {totalGiB} GiB ({alarmAt}). Worktree retention is {retentionText}.",
                $"runner={runnerId}; path={volume}; usedPercent={usedPercent}; threshold={settings.UsedPercent}; "
                    + $"freeBytes={disk.FreeBytes.ToString(CultureInfo.InvariantCulture)}; "
                    + $"totalBytes={disk.TotalBytes.ToString(CultureInfo.InvariantCulture)}; "
                    + $"minFreeBytes={minFreeBytes.ToString(CultureInfo.InvariantCulture)}; "
                    + $"observedAt={reading.ObservedAt:O}; retention={retentionEvidence}",
                reading.ObservedAt.UtcDateTime, null, [AttentionAction.OpenDrawer],
                ConditionKey: $"workspace-disk-low:{runnerId}"));
        }
        return items;
    }

    private static IEnumerable<AttentionItemDto> BuildHostIoWaitItems(HostIoWaitAttentionState.Episode[] episodes)
    {
        const string utcFormat = "yyyy-MM-dd HH:mm:ss 'UTC'";
        foreach (var episode in episodes)
        {
            var since = episode.Since.ToString(utcFormat, CultureInfo.InvariantCulture);
            var lastAt = episode.LastValid.At.ToString(utcFormat, CultureInfo.InvariantCulture);
            var percent = episode.LastValid.Percent.ToString("F1", CultureInfo.InvariantCulture);
            var requirement = FormattableString.Invariant(
                $"above {HostIoWaitAttentionState.RaisePercent}% for at least {HostIoWaitAttentionState.RaiseMinutes} minutes");
            var headline = !episode.CurrentKnown
                ? $"Current iowait unknown. Last known {percent}% at {lastAt}."
                : episode.LastValid.Percent > HostIoWaitAttentionState.RaisePercent
                    ? $"{percent}% iowait, {requirement}, since {since}"
                    : FormattableString.Invariant(
                        $"{percent}% iowait. Recovery requires {HostIoWaitAttentionState.ClearSeconds} seconds at or below {HostIoWaitAttentionState.ClearPercent}%.");

            yield return new AttentionItemDto(
                AttentionKind.HostIoWaitSustained, AlertSeverity.Warning,
                null, null, null, null,
                $"{episode.HostKey} sustained I/O wait",
                headline,
                $"Episode started at {since} ({requirement}). Last valid iowait was {percent}% at {lastAt}.",
                episode.Since.UtcDateTime, null, [],
                ConditionKey: FormattableString.Invariant(
                    $"host-iowait:{episode.HostKey}:{episode.RunnerStoreId:N}:{episode.BootId:N}:{episode.Sequence}"));
        }
    }

    /// <summary>
    /// S-7: integers, so 85.0 percent is exactly 85. <see cref="Int128"/> keeps <c>100 * Total</c> exact
    /// for any long. A reading that cannot be a disk (no total, free outside 0..total) raises nothing.
    /// </summary>
    internal static bool IsWorkspaceDiskLow(long freeBytes, long totalBytes, int usedPercent) =>
        totalBytes > 0 && freeBytes >= 0 && freeBytes <= totalBytes
        && (Int128)100 * (totalBytes - freeBytes) >= (Int128)usedPercent * totalBytes;

    /// <summary>
    /// CARD-1794 (5): free bytes strictly below <paramref name="minFreeGiB"/> GiB on a usable reading. 0 is off.
    /// </summary>
    internal static bool IsWorkspaceDiskUnderFloor(long freeBytes, long totalBytes, int minFreeGiB) =>
        minFreeGiB > 0 && totalBytes > 0 && freeBytes >= 0 && freeBytes <= totalBytes
        && freeBytes < (long)minFreeGiB << 30;

    /// <summary>
    /// The retention mode from configuration (test design §Slices: not from S1's settings type, so the
    /// slices stay independent). Anything but a parsed <c>true</c> for <c>Enabled</c> is Off.
    /// </summary>
    internal static string WorkspaceRetentionMode(IConfiguration? configuration)
    {
        static bool IsTrue(string? value) => bool.TryParse(value, out var parsed) && parsed;
        if (configuration is null || !IsTrue(configuration["RunnerWorktreeRetention:Enabled"])) return "Off";
        return IsTrue(configuration["RunnerWorktreeRetention:Execute"]) ? "Execute" : "DryRun";
    }
}
