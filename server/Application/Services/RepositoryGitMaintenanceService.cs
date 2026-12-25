using System.Globalization;
using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Enums;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Antiphon.Server.Application.Services;

/// <summary>One repository after a nightly pass: what the pass did, the counts it left, and the locks a step
/// stopped by its limit or by cancellation could have taken that were written while it ran.</summary>
public sealed record RepositoryGitMaintenanceObservation(
    string Repository, string Outcome, string? Reason, int LooseObjects, int Packs, int LooseRefs, DateTimeOffset ObservedAt,
    IReadOnlyList<RepositoryGitLeftLock> LeftLocks);

/// <summary>A lock a stopped step may have left, with the write time it had when the step stopped.</summary>
public sealed record RepositoryGitLeftLock(string Path, DateTime WrittenUtc);

/// <summary>
/// CARD-2711. Nightly git maintenance of each main repository listed in
/// <see cref="RepositoryGitMaintenanceSettings.Repositories"/> (default: Antiphon's own checkout): <c>pack-refs</c>,
/// <c>commit-graph</c>, <c>loose-objects</c> and <c>incremental-repack</c> through
/// <c>git maintenance run --task</c>, one at a time (<see cref="IGitMaintenanceProcess"/>: below-normal
/// priority, limited pack threads, a time limit each). <c>maintenance.auto=false</c> and
/// <c>gc.auto=0</c> are written to the repository config before the first step, so a fetch never
/// starts a gc. Before every step the pass defers to the next night while a land is in its git, push
/// or confirm phase or a release cut, nightly or Impact run holds the native-run lock on this machine,
/// and it stops for a repository whose <c>objects/maintenance.lock</c> exists: git would skip the work
/// and still exit 0. A step stopped by its limit or by cancellation stops that repository and records
/// the locks that step could have taken that were written since it started, with their write times
/// (<see cref="LocksWrittenSince"/>). It never deletes a lock and never runs <c>git gc</c>.
/// <para>
/// The gate is read before each step, not held during it. A land that starts while a step runs is
/// not blocked. loose-objects and incremental-repack run safely beside it, but pack-refs holds
/// <c>packed-refs.lock</c>, so a land's ref update or branch delete in that window can fail.
/// </para>
/// </summary>
public sealed class RepositoryGitMaintenanceService(
    IRepositoryGitMaintenanceStore store,
    IGitMaintenanceProcess git,
    RepositoryGitMaintenanceState state,
    IOptions<RepositoryGitMaintenanceSettings> settings,
    TimeProvider clock,
    ILogger<RepositoryGitMaintenanceService> logger)
{
    public static readonly IReadOnlyList<string> Tasks = ["pack-refs", "commit-graph", "loose-objects", "incremental-repack"];

    internal static readonly TimeSpan ConfigLimit = TimeSpan.FromMinutes(1);

    /// <summary>A lock's write time may read slightly before the step's start (coarse filesystem clocks).</summary>
    internal static readonly TimeSpan LockClockSlack = TimeSpan.FromSeconds(2);

    public async Task<IReadOnlyList<RepositoryGitMaintenanceObservation>> RunAsync(CancellationToken ct)
    {
        var options = settings.Value;
        var repositories = MainRepositories(options.RepositoryList());
        var rows = new List<RepositoryGitMaintenanceObservation>(repositories.Count);
        try
        {
            foreach (var repository in repositories)
            {
                ct.ThrowIfCancellationRequested();
                (string Outcome, string? Reason, IReadOnlyList<RepositoryGitLeftLock> LeftLocks) result;
                try { result = await MaintainAsync(repository, options, ct); }
                catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
                {
                    logger.LogWarning(ex, "Repository git maintenance repo={Repository} failed", repository);
                    result = ("failed", "error", []);
                }

                var gitDir = Path.Combine(repository, ".git");
                var row = new RepositoryGitMaintenanceObservation(repository, result.Outcome, result.Reason,
                    CountLooseObjects(gitDir), CountPacks(gitDir), CountLooseRefs(gitDir), clock.GetUtcNow(), result.LeftLocks);
                logger.LogInformation(
                    "Repository git maintenance repo={Repository} outcome={Outcome} reason={Reason} looseObjects={LooseObjects} packs={Packs} looseRefs={LooseRefs} leftLocks={LeftLocks}",
                    row.Repository, row.Outcome, row.Reason ?? "", row.LooseObjects, row.Packs, row.LooseRefs, string.Join(";", row.LeftLocks.Select(l => l.Path)));
                rows.Add(row);
            }

            if (repositories.Count == 0)
                logger.LogInformation("Repository git maintenance repos=0");
        }
        finally
        {
            // A cancelled pass (server shutdown) still raises what its stopped step left.
            state.Record(rows);
        }
        return rows;
    }

    private async Task<(string Outcome, string? Reason, IReadOnlyList<RepositoryGitLeftLock> LeftLocks)> MaintainAsync(
        string repository, RepositoryGitMaintenanceSettings options, CancellationToken ct)
    {
        var lockPath = MaintenanceLockPath(repository);
        var limit = TimeSpan.FromMinutes(options.StepTimeoutMinutes);
        var threads = "pack.threads=" + options.PackThreads.ToString(CultureInfo.InvariantCulture);
        var configured = false;
        var failed = new List<string>();
        foreach (var task in Tasks)
        {
            if (await BusyAsync(options, ct) is { } busy)
                return ("deferred", busy + " before=" + task, []);
            if (File.Exists(lockPath))
                return ("skipped", "maintenance_lock before=" + task, []);
            if (!configured)
            {
                foreach (var (key, value) in new[] { ("maintenance.auto", "false"), ("gc.auto", "0") })
                    if (!(await git.RunAsync(repository, ["config", "--local", key, value], ConfigLimit, ct)).Succeeded)
                        return ("failed", "config " + key, []);
                configured = true;
            }

            var started = clock.GetUtcNow().UtcDateTime;
            string? stopped = null;
            try
            {
                var step = await git.RunAsync(repository, ["-c", threads, "maintenance", "run", "--task=" + task], limit, ct);
                if (step.TimedOut)
                    stopped = task + ":timeout";
                else if (!step.Succeeded)
                    failed.Add(task + ":exit=" + step.ExitCode.ToString(CultureInfo.InvariantCulture));
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                stopped = task + ":cancelled";
            }

            if (stopped is not null)
            {
                failed.Add(stopped);
                return ("failed", string.Join(",", failed), LocksWrittenSince(repository, task, started));
            }
        }

        return failed.Count == 0 ? ("ran", null, []) : ("failed", string.Join(",", failed), []);
    }

    /// <summary>The locks <paramref name="task"/> could have taken that were written at or after
    /// <paramref name="startedUtc"/>: <c>objects/maintenance.lock</c>, and <c>packed-refs.lock</c> and <c>refs/**</c> for
    /// pack-refs, <c>objects/info/**</c> for commit-graph, <c>objects/pack/multi-pack-index.lock</c> for
    /// incremental-repack. Never <c>.git/worktrees/**</c> or <c>index.lock</c>: another worktree's git holds those.</summary>
    internal static IReadOnlyList<RepositoryGitLeftLock> LocksWrittenSince(string repository, string task, DateTime startedUtc)
    {
        var gitDir = Path.Combine(repository, ".git");
        var since = startedUtc - LockClockSlack;
        string[] candidates = task switch
        {
            "pack-refs" => [Path.Combine(gitDir, "packed-refs.lock"), .. LocksUnder(Path.Combine(gitDir, "refs"))],
            "commit-graph" => LocksUnder(Path.Combine(gitDir, "objects", "info")),
            "incremental-repack" => [Path.Combine(gitDir, "objects", "pack", "multi-pack-index.lock")],
            _ => [],
        };
        var found = new List<RepositoryGitLeftLock>();
        foreach (var path in candidates.Append(MaintenanceLockPath(repository)))
        {
            try
            {
                if (File.Exists(path) && File.GetLastWriteTimeUtc(path) is var written && written >= since)
                    found.Add(new RepositoryGitLeftLock(path, written));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
        return found.OrderBy(l => l.Path, StringComparer.Ordinal).ToList();
    }

    private static string[] LocksUnder(string directory)
    {
        try
        {
            return Directory.Exists(directory)
                ? Directory.GetFiles(directory, "*.lock",
                    new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true, AttributesToSkip = 0 })
                : [];
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return [];
        }
    }

    /// <summary>Why no step may start now, or null.</summary>
    private async Task<string?> BusyAsync(RepositoryGitMaintenanceSettings options, CancellationToken ct)
    {
        if (!string.IsNullOrWhiteSpace(options.ReleaseLaneLockPath) && File.Exists(options.ReleaseLaneLockPath))
            return "release_lane_active";
        foreach (var (request, landing) in await store.ListRunningLandsAsync(ct))
        {
            var (phase, _) = LandRequestStatusDto.CurrentPhase(request, landing);
            if (phase is "git" or "push" or "confirm")
                return "landing_" + phase + " task=" + request.TaskId.ToString("D");
        }
        return null;
    }

    /// <summary>Distinct paths whose <c>.git</c> is a real directory: main repositories, not worktrees or subfolders.</summary>
    internal static IReadOnlyList<string> MainRepositories(IEnumerable<string> paths)
    {
        var comparer = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
        var found = new List<string>();
        var seen = new HashSet<string>(comparer);
        foreach (var path in paths)
        {
            string full;
            try
            {
                full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
                var gitDir = Path.Combine(full, ".git");
                if (!Directory.Exists(gitDir) || (File.GetAttributes(gitDir) & FileAttributes.ReparsePoint) != 0)
                    continue;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
            {
                continue;
            }
            if (seen.Add(full)) found.Add(full);
        }
        return found;
    }

    internal static string MaintenanceLockPath(string repository) =>
        Path.Combine(repository, ".git", "objects", "maintenance.lock");

    internal static int CountLooseObjects(string gitDir)
    {
        var count = 0;
        foreach (var dir in SafeDirectories(Path.Combine(gitDir, "objects")))
        {
            var name = Path.GetFileName(dir);
            if (name.Length == 2 && Uri.IsHexDigit(name[0]) && Uri.IsHexDigit(name[1]))
                count += SafeCount(() => Directory.EnumerateFiles(dir).Count());
        }
        return count;
    }

    internal static int CountPacks(string gitDir) =>
        SafeCount(() => Directory.EnumerateFiles(Path.Combine(gitDir, "objects", "pack"), "*.pack").Count());

    internal static int CountLooseRefs(string gitDir) =>
        SafeCount(() => Directory.EnumerateFiles(Path.Combine(gitDir, "refs"), "*", SearchOption.AllDirectories)
            .Count(file => !file.EndsWith(".lock", StringComparison.Ordinal)));

    private static IEnumerable<string> SafeDirectories(string path)
    {
        try { return Directory.Exists(path) ? Directory.GetDirectories(path) : []; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return []; }
    }

    private static int SafeCount(Func<int> count)
    {
        try { return count(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return 0; }
    }
}

/// <summary>
/// CARD-2711. The last pass's observations, and the attention they raise. Process-local: after a
/// restart nothing is raised until the next pass. The locks are read live, so deleting one clears the item.
/// </summary>
public sealed class RepositoryGitMaintenanceState(IOptions<RepositoryGitMaintenanceSettings> settings, TimeProvider clock)
{
    internal static readonly TimeSpan LockAttentionAge = TimeSpan.FromDays(1);

    /// <summary>A left lock is named only once it is at least this old, so a live git's brief hold is skipped.</summary>
    internal static readonly TimeSpan LeftLockMinimumAge = TimeSpan.FromMinutes(1);

    private IReadOnlyList<RepositoryGitMaintenanceObservation> _last = [];

    public IReadOnlyList<RepositoryGitMaintenanceObservation> Last => Volatile.Read(ref _last);

    public void Record(IReadOnlyList<RepositoryGitMaintenanceObservation> rows) => Volatile.Write(ref _last, rows);

    public IReadOnlyList<AttentionItemDto> Attention()
    {
        var options = settings.Value;
        var now = clock.GetUtcNow().UtcDateTime;
        var items = new List<AttentionItemDto>();
        foreach (var row in Last)
        {
            var problems = new List<string>();
            var actions = new List<string>();
            DateTime since = row.ObservedAt.UtcDateTime;
            var lockPath = RepositoryGitMaintenanceService.MaintenanceLockPath(row.Repository);
            var left = row.LeftLocks.Where(l => StillLeft(l, now)).Select(l => l.Path).ToList();
            if (left.Count > 0)
            {
                problems.Add("the stopped step (" + row.Reason + ") may have left " + string.Join(", ", left));
                actions.Add("Check that no git process is running in this repository, then delete each such lock by hand");
            }

            DateTime? lockWritten = null;
            try { if (File.Exists(lockPath)) lockWritten = File.GetLastWriteTimeUtc(lockPath); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            if (lockWritten is { } written && now - written > LockAttentionAge && !left.Contains(lockPath))
            {
                since = written;
                problems.Add(FormattableString.Invariant($"maintenance.lock is {(now - written).TotalHours:0} h old"));
                actions.Add("git maintenance skips this repository and still exits 0. Check that no git maintenance or git gc"
                    + " process is running on this machine, then delete " + lockPath + " by hand");
            }

            var over = new List<string>();
            if (row.LooseObjects > options.LooseObjectLimit) over.Add(Count("loose objects", row.LooseObjects, options.LooseObjectLimit));
            if (row.Packs > options.PackLimit) over.Add(Count("packs", row.Packs, options.PackLimit));
            if (row.LooseRefs > options.LooseRefLimit) over.Add(Count("loose refs", row.LooseRefs, options.LooseRefLimit));
            if (over.Count > 0)
            {
                problems.AddRange(over);
                actions.Add("Read the last \"Repository git maintenance\" log line for why the pass did not keep up (outcome="
                    + row.Outcome + "), then run git maintenance run --task=<pack-refs|commit-graph|loose-objects|incremental-repack>"
                    + " by hand in a quiet hour");
            }
            if (problems.Count == 0) continue;

            items.Add(new AttentionItemDto(
                AttentionKind.RepositoryMaintenanceNeeded, AlertSeverity.Warning,
                null, null, null, null,
                "Git maintenance needed: " + row.Repository,
                string.Join("; ", problems) + ". " + string.Join(". ", actions) + ".",
                FormattableString.Invariant(
                    $"repo={row.Repository}; outcome={row.Outcome}; reason={row.Reason ?? ""}; looseObjects={row.LooseObjects}; packs={row.Packs}; looseRefs={row.LooseRefs}; leftLocks={string.Join(";", left)}; observedAt={row.ObservedAt:O}"),
                since, null, [],
                ConditionKey: "repository-git-maintenance:" + row.Repository));
        }
        return items;
    }

    /// <summary>The same file the step left (same write time), at least <see cref="LeftLockMinimumAge"/> old. A lock
    /// deleted and re-created by a later git has a new write time; a live git's brief hold is younger.</summary>
    private static bool StillLeft(RepositoryGitLeftLock left, DateTime now)
    {
        try
        {
            return File.Exists(left.Path) && File.GetLastWriteTimeUtc(left.Path) == left.WrittenUtc
                && now - left.WrittenUtc >= LeftLockMinimumAge;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static string Count(string what, int value, int limit) =>
        FormattableString.Invariant($"{value:N0} {what} (limit {limit:N0})");
}
