using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Antiphon.GitApi;
using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Exceptions;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Git;
using Antiphon.SessionRunner.Contracts;
using Microsoft.Extensions.Options;

namespace Antiphon.Server.Application.Services;

/// <summary>
/// CARD-0824 S4a (amendment §3.2, test design T-D-1..T-D-8). The automatic release of terminal desktop
/// <c>card-task-&lt;id8&gt;</c> worktrees. Each tick reads the candidates from one DB query (oldest
/// <c>CompletedAt</c> first), holds every task a server fact keeps (live, settling, land, sync debt, shared
/// path, live session, unresolved report, open dependent, leased slot, a release someone else filed), then for at
/// most <c>MaxReleasesPerTick</c> candidates runs a read-only pre-check (leaf, root, reparse point, main worktree,
/// clean status, HEAD on the branch, publication on origin including an exact task rescue) and
/// files a SYSTEM release through <see cref="TaskWorktreeRetirementService.ReleaseSystemAsync"/>, retired
/// through <see cref="TaskWorktreeRetirementService.TryRetireAsync"/> only: the guarded removal re-proves every
/// fact under the repository lease. A dirty or unpushed tree is never removed; its Held row (path, branch, head,
/// origin tip, reason) is the evidence. A refused task backs off (60 min doubling to 24 h) and stops after
/// <c>MaxRefusedAttempts</c>. Every evaluation is a run candidate row (<c>Scope = desktop-legacy-release</c>,
/// Lane <c>DesktopLegacyPolicy</c>; no migration).
///
/// Review 1dcb8d90 D-2: every pre-check, whatever its outcome, counts against <c>MaxReleasesPerTick</c>. A task the
/// pre-check (or the filing) held is remembered per task (a <c>desktop-legacy-check:&lt;id&gt;</c> cursor) and not
/// pre-checked again until its backoff (the T-D-4 shape: <c>RefusedRecheckMinutes</c> doubling to
/// <c>RefusedRecheckMaxHours</c>) has passed; a missing directory with no release is settled (recorded once, never
/// re-checked) until the task's facts change. Never-checked tasks go first, oldest first, then the least recently
/// checked, so a held backlog cannot starve a newer eligible tree. An unchanged Held or over-cap row is not rewritten,
/// and the pause follows only a tick's real filing or removal.
/// CARD-1729 Phase 9: the reads and adds go through <see cref="IDesktopLegacyReleaseStore"/> and the saves through
/// <see cref="IUnitOfWork"/>, on the scope's context.
/// </summary>
public sealed class DesktopLegacyReleasePolicyService
{
    public const string Scope = RepositoryLeasePurposes.DesktopLegacyRelease;
    public const string Lane = "DesktopLegacyPolicy";
    /// <summary>CARD-2696: the build-output prune phase writes its own run and rows.</summary>
    public const string PruneScope = "desktop-legacy-prune";
    public const string PruneLane = "DesktopLegacyPrune";
    public const string ReleaseReason = "CARD-0824 S4a terminal>=48h";
    // Durable disposition. A retry must keep the branch even after a restart or a settings change.
    internal const string ReportedRelease = "CARD-0670 reported non-Code task, keep branch";
    public const string MirrorOwnedReason = "runner_mirror_owned_by_retention";
    /// <summary>CARD-1714: the guarded removal refused before the move: a path the no-follow delete cannot open.</summary>
    public const string PathTooLong = WorktreeRemovalReasons.PathTooLong;
    /// <summary>The same refusal for a name Win32 cannot open, such as <c>nul</c> or a trailing dot.</summary>
    public const string PathNameUnsupported = WorktreeRemovalReasons.PathNameUnsupported;

    // \z, never $: in .NET $ also matches just before a final newline (CARD-1677 review d0b57b9c A-3).
    private static readonly Regex LeafPattern = new(@"^card-task-(?<id>[0-9a-f]{8})\z",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);
    private static readonly AgentTaskStatus[] Terminal = [AgentTaskStatus.Succeeded, AgentTaskStatus.Failed, AgentTaskStatus.Canceled];

    private readonly IDesktopLegacyReleaseStore _store;
    private readonly IUnitOfWork _work;
    private readonly TaskWorktreeRetirementService _retirement;
    private readonly ILandingGit _git;
    private readonly IRepositoryMutationLease _leases;
    private readonly IOptionsMonitor<WorktreeLegacyReleaseSettings> _settings;
    private readonly IOptionsMonitor<RunnerWorktreeRetentionSettings> _retention;
    private readonly GitSettings _gitSettings;
    private readonly TimeProvider _clock;
    private readonly ILogger<DesktopLegacyReleasePolicyService> _logger;
    private readonly WorkspaceDiskPressure? _pressure;
    private readonly WorktreeBuildOutputPrune? _prune;
    private readonly WorkspaceUseAdmission? _admission;

    public DesktopLegacyReleasePolicyService(IDesktopLegacyReleaseStore store, IUnitOfWork work,
        TaskWorktreeRetirementService retirement, ILandingGit git,
        IRepositoryMutationLease leases, IOptionsMonitor<WorktreeLegacyReleaseSettings> settings,
        IOptionsMonitor<RunnerWorktreeRetentionSettings> retention,
        IOptions<GitSettings> gitSettings, TimeProvider clock, ILogger<DesktopLegacyReleasePolicyService> logger,
        WorkspaceDiskPressure? pressure = null, WorktreeBuildOutputPrune? prune = null, WorkspaceUseAdmission? admission = null)
    {
        _store = store;
        _work = work;
        _retirement = retirement;
        _git = git;
        _leases = leases;
        _settings = settings;
        _retention = retention;
        _gitSettings = gitSettings.Value;
        _clock = clock;
        _logger = logger;
        _pressure = pressure;
        _prune = prune;
        _admission = admission;
    }

    /// <summary>Test-only (S-4): invoked with the row's task id (or empty) after each candidate row is recorded.</summary>
    internal Action<Guid>? OnRow { get; set; }
    internal Func<string, Guid, CancellationToken, Task>? DesktopBoundaryAsync { get; set; }

    /// <summary>
    /// Test-only (CARD-2782). Invoked after this tick has read a cursor key as absent and before it inserts that key.
    /// </summary>
    internal Func<string, CancellationToken, Task>? BeforeAbsentCursorInsertAsync { get; set; }

    public sealed record TickResult(Guid? RunId, int Examined, int Eligible, int Filed, int Retired, int BackedOff, string? Stopped);

    public sealed record SettingsRead(bool Enabled, string? Reason, WorktreeLegacyReleaseSettings? Settings);

    /// <summary>
    /// T-D-1/G-63. The current settings, never throwing: an invalid hot reload (the validators refuse it, so the
    /// monitor throws) counts as disabled (fail safe) and logs one Warning per read.
    /// </summary>
    public static SettingsRead ReadSettings(IOptionsMonitor<WorktreeLegacyReleaseSettings> monitor, ILogger? logger = null)
    {
        WorktreeLegacyReleaseSettings current;
        try
        {
            current = monitor.CurrentValue;
        }
        catch (OptionsValidationException ex)
        {
            logger?.LogWarning("WorktreeLegacyRelease settings are invalid; desktop legacy release is treated as disabled: {Failures}",
                string.Join("; ", ex.Failures));
            return new(false, "settings_invalid", null);
        }
        return current.Enabled ? new(true, null, current) : new(false, "disabled", current);
    }

    /// <summary>V-27/G-35/G-36: exactly <c>card-task-&lt;id8&gt;</c> of this task, end-anchored with <c>\z</c>.</summary>
    public static bool IsLegacyLeaf(string? leaf, string id8)
    {
        if (leaf is null) return false;
        var match = LeafPattern.Match(leaf);
        return match.Success && string.Equals(match.Groups["id"].Value, id8, StringComparison.Ordinal);
    }

    internal static string RetryCursorKey(Guid taskId) => "desktop-legacy-retry:" + taskId.ToString("N");

    internal static string RowCursorKey(Guid taskId) => "desktop-legacy:" + taskId.ToString("N");

    internal static string CheckCursorKey(Guid taskId) => "desktop-legacy-check:" + taskId.ToString("N");

    internal static string PruneCursorKey(Guid taskId) => "desktop-legacy-prune:" + taskId.ToString("N");

    public Task<TickResult> RunTickAsync(CancellationToken ct, bool preview = false) =>
        RunTickCoreAsync(preview, scheduled: false, ct);

    internal Task<TickResult> RunScheduledAsync(CancellationToken ct) =>
        RunTickCoreAsync(preview: false, scheduled: true, ct);

    private async Task<TickResult> RunTickCoreAsync(bool preview, bool scheduled, CancellationToken ct)
    {
        var read = ReadSettings(_settings, _logger);
        // G-1: a disabled tick does nothing at all. T-D-8: the operator preview runs while disabled.
        if (read.Settings is null || (!preview && !read.Enabled))
            return new TickResult(null, 0, 0, 0, 0, 0, read.Reason);
        var settings = read.Settings;
        // G-5: the preview is dry whatever Execute says.
        var execute = settings.Execute && !preview;
        var tickStarted = Now();
        var reading = scheduled ? _pressure?.Read(RunnerPlatformWire.DesktopId) : null;
        var pressure = reading is { Warn: true } or { Emergency: true } or { Hold: true };
        if (scheduled && !pressure && await _store.HasRecentRunAsync(Scope, tickStarted.AddMinutes(-45), ct))
            return new TickResult(null, 0, 0, 0, 0, 0, "recent_tick");

        var run = new WorktreeResidueRun
        {
            Id = Guid.NewGuid(), StartedAt = tickStarted, Execute = execute, Preview = preview,
            ActionBudget = pressure ? settings.MaxReleasesPerTick : Math.Min(50, settings.MaxReleasesPerTick), Scope = Scope,
        };
        _store.AddRun(run);
        await _work.SaveAsync(ct);

        var root = ResolveRoot();
        // T-D-7: one DB query; a task whose current attempt is already retired is no candidate.
        var candidates = await _store.ListCandidatesAsync(ct);
        var facts = await Facts.LoadAsync(_store, null, ct);
        var rowCursors = preview ? new Dictionary<string, WorktreeResidueCandidateCursor>(StringComparer.Ordinal)
            : await LoadCursorsAsync(candidates.Select(t => RowCursorKey(t.Id)).ToList(), ct);
        // The retry (T-D-4) and pre-check (D-2) cursors of every candidate, in one load.
        var taskCursors = await LoadCursorsAsync(candidates.SelectMany(t => new[] { RetryCursorKey(t.Id), CheckCursorKey(t.Id) }).ToList(), ct);
        var released = await _store.ListActiveReleasesAsync(ct);
        var activeRelease = released.Select(r => (r.TaskId, r.TaskAttempt)).ToHashSet();

        var eligible = new List<AgentTask>();
        foreach (var task in candidates)
        {
            if (DesktopBoundaryAsync is not null) await DesktopBoundaryAsync("before:legacy-candidate", task.Id, ct);
            var reason = ReleaseHold(task, facts, settings, root, tickStarted);
            if (reason is null && DesktopBoundaryAsync is not null) await DesktopBoundaryAsync("unsafe:legacy-candidate", task.Id, ct);
            if (reason is null) eligible.Add(task);
            else await CursorRowAsync(run, rowCursors, task, WorktreeResidueCandidateOutcome.Held, reason, preview, ct);
        }

        // T-D-7: never-checked first (oldest first), then due retries and re-checks by last evaluation; backed-off,
        // exhausted and settled rows are Held and consume no cap (G-58).
        var ordered = new List<AgentTask>();
        var due = new List<(AgentTask Task, DateTime Last)>();
        var backedOff = 0;
        foreach (var task in eligible)
        {
            var legacyStart = task.CompletedAt!.Value.AddHours(settings.MinTerminalHours);
            WorktreeResidueCandidateCursor? CurrentCursor(string key)
            {
                var cursor = taskCursors.GetValueOrDefault(key);
                if (cursor is null || tickStarted < legacyStart || cursor.LastEvaluatedAt >= legacyStart)
                    return cursor;

                // RecordCheck and StampRetry reuse the tracked row. Start both counts fresh at the legacy threshold.
                if (!preview)
                {
                    cursor.LastOutcomeKey = null;
                    cursor.NotBefore = null;
                }
                return null;
            }

            var retry = RetryState.Parse(CurrentCursor(RetryCursorKey(task.Id)));
            var check = CheckState.Parse(CurrentCursor(CheckCursorKey(task.Id)), Fingerprint(task));
            if (retry is not null && retry.Count >= settings.MaxRefusedAttempts)
                await CursorRowAsync(run, rowCursors, task, WorktreeResidueCandidateOutcome.Held, "retry_exhausted", preview, ct);
            else if (retry?.NotBefore is { } notBefore && notBefore > Now())
            {
                backedOff++;
                await CursorRowAsync(run, rowCursors, task, WorktreeResidueCandidateOutcome.Held, "refused_recheck_pending", preview, ct);
            }
            else if (check is { Kind: CheckState.Settled })
                await CursorRowAsync(run, rowCursors, task, WorktreeResidueCandidateOutcome.Held, check.Reason, preview, ct);
            else if (check is { Kind: CheckState.Held, NotBefore: { } recheck } && recheck > Now())
            {
                backedOff++;
                await CursorRowAsync(run, rowCursors, task, WorktreeResidueCandidateOutcome.Held, check.Reason, preview, ct);
            }
            else if (!activeRelease.Contains((task.Id, task.Attempt)) && DirectoryMissing(task.WorktreePath!))
            {
                // D-2: one stat, no git and no cap. A filed release is never settled here: a tree its command set aside
                // is finished by the guarded removal.
                if (!preview) await RecordCheck(taskCursors, task, "directory_absent", settled: true, settings, ct);
                await CursorRowAsync(run, rowCursors, task, WorktreeResidueCandidateOutcome.Held, "directory_absent", preview, ct);
            }
            else if (retry is null && check is null)
                ordered.Add(task);
            else
                due.Add((task, retry is null ? check!.Last : check is null ? retry.Last : Max(retry.Last, check.Last)));
        }
        var unseen = ordered.Count;
        ordered.AddRange(due.OrderBy(r => r.Last).ThenBy(r => r.Task.CompletedAt).Select(r => r.Task));

        var prechecks = 0;
        var reportedChecks = 0;
        var wrote = false;
        var filed = 0;
        var retired = 0;
        var measuredRetirements = 0;
        long removedPayloadBytes = 0;
        var leaseDeferrals = 0;
        string? stopped = null;
        foreach (var candidate in ordered)
        {
            // G-7/G-9 (D-2): the cap bounds the pre-checks, whatever their outcome, before any per-candidate git call.
            var reported = UsesRunnerRetention(candidate, settings, tickStarted);
            if (prechecks >= run.ActionBudget || (reported && reportedChecks >= 10))
            {
                await CursorRowAsync(run, rowCursors, candidate, WorktreeResidueCandidateOutcome.Deferred, "over_cap", preview, ct);
                continue;
            }
            // D-2: the pause follows only a real filing or removal; A-2: the switch is read after it.
            if (wrote && settings.PauseBetweenSeconds > 0)
                await Task.Delay(TimeSpan.FromSeconds(settings.PauseBetweenSeconds), _clock, ct);
            stopped = StopReason(preview, execute, tickStarted);
            if (stopped is not null)
            {
                await RowAsync(run, WorktreeResidueCandidateOutcome.Deferred, stopped, null, null, ct);
                _logger.LogWarning("Desktop legacy release stopped after {Prechecks} pre-check(s): {Reason}", prechecks, stopped);
                break;
            }

            prechecks++;
            if (reported) reportedChecks++;
            var outcome = await ActAsync(run, candidate, settings, root, execute, reported, rowCursors, taskCursors, preview, tickStarted, ct);
            wrote = outcome.Wrote;
            if (outcome.Filed) filed++;
            if (outcome.Retired) retired++;
            if (outcome.RemovedPayloadBytes is long bytes)
            {
                measuredRetirements++;
                removedPayloadBytes += bytes;
            }
            if (outcome.LeaseDeferred) leaseDeferrals++;
            if (outcome.Stopped is not null)
            {
                stopped = outcome.Stopped;
                _logger.LogWarning("Desktop legacy release stopped after {Prechecks} pre-check(s): {Reason}", prechecks, stopped);
                break;
            }
        }

        if (stopped is null && settings.PruneBuildOutput && (execute || preview))
            await PruneBuildOutputAsync(candidates, facts, settings, root, execute, preview, tickStarted, ct);

        // CARD-1708: an executing tick the switch did not stop prunes salvage refs past their retention; Review
        // 9222cb00 B-3: the switch is re-read before each delete, and a refusal stops the tick.
        if (execute && stopped is null && StopReason(preview, execute, tickStarted) is null)
            stopped = await PruneSalvageAsync(settings, tickStarted, ct);

        run.FinishedAt = Now();
        await _work.SaveAsync(ct);
        var unseenChecked = Math.Min(unseen, prechecks);
        _logger.LogInformation(
            "Desktop legacy release run {RunId} preview={Preview} execute={Execute} mode={Mode} budget={Budget} checks={Checks} unseen={Unseen} due={Due} leaseDeferrals={LeaseDeferrals} elapsedMs={ElapsedMs} examined {Examined} eligible {Eligible} backedOff {BackedOff} filed {Filed} retired {Retired} measuredRetirements={MeasuredRetirements} removedPayloadBytes={RemovedPayloadBytes}{Stopped}",
            run.Id, preview, execute, pressure ? "pressure" : "ordinary", run.ActionBudget, prechecks, unseenChecked,
            prechecks - unseenChecked, leaseDeferrals, (run.FinishedAt.Value - tickStarted).TotalMilliseconds,
            candidates.Count, eligible.Count, backedOff, filed, retired, measuredRetirements, removedPayloadBytes,
            stopped is null ? "" : " stopped=" + stopped);
        return new TickResult(run.Id, candidates.Count, eligible.Count, filed, retired, backedOff, stopped);
    }

    /// <summary>
    /// CARD-2696. The second phase: finished trees keep their source, <c>.git</c> and <c>.antiphon</c> and lose their old
    /// build output (<see cref="WorktreeBuildOutputPrune"/>) before the whole-tree release is due, or while it holds
    /// them. Its run (<see cref="PruneScope"/>) exists only when a tree is ready; a tree an owner holds writes no row,
    /// because the release phase already records that hold. A settled tree is not listed again until its facts change.
    /// </summary>
    private async Task PruneBuildOutputAsync(List<AgentTask> candidates, Facts facts, WorktreeLegacyReleaseSettings settings,
        string root, bool execute, bool preview, DateTime tickStarted, CancellationToken ct)
    {
        if (_prune is null)
        {
            _logger.LogWarning("Desktop build-output prune is on but not registered; nothing is pruned");
            return;
        }
        var started = Now();
        var eligible = candidates.Where(t => Classify(t, facts, settings.PruneMinTerminalHours, root, started) is null
            && !DirectoryMissing(t.WorktreePath!)).ToList();
        var cursors = await LoadCursorsAsync(eligible.Select(t => PruneCursorKey(t.Id)).ToList(), ct);
        var ready = eligible
            .Select(t => (Task: t, Check: CheckState.Parse(cursors.GetValueOrDefault(PruneCursorKey(t.Id)), Fingerprint(t))))
            .Where(c => c.Check is null || (c.Check.Kind == CheckState.Held && !(c.Check.NotBefore > started)))
            .OrderBy(c => c.Check?.Last ?? DateTime.MinValue).ThenBy(c => c.Task.CompletedAt).Select(c => c.Task).ToList();
        if (ready.Count == 0) return;

        var run = new WorktreeResidueRun
        {
            Id = Guid.NewGuid(), StartedAt = started, Execute = execute, Preview = preview, ActionBudget = ready.Count, Scope = PruneScope,
        };
        _store.AddRun(run);
        await _work.SaveAsync(ct);

        // Re-read before every tree and folder.
        string? Stop() => StopReason(preview, execute, tickStarted)
            ?? (ReadSettings(_settings, _logger).Settings?.PruneBuildOutput == true ? null : "tick_stopped_prune_off");
        async Task Remember(AgentTask task, string reason, bool settled)
        {
            if (!preview) await RecordCheck(cursors, task, reason, settled, settings, ct, PruneCursorKey(task.Id));
        }

        int worktrees = 0, pruned = 0, folders = 0;
        long bytes = 0;
        var skipped = new SortedDictionary<string, int>(StringComparer.Ordinal);
        string? stopped = null;
        foreach (var task in ready)
        {
            stopped = Stop();
            if (stopped is null)
            {
                try
                {
                    if (await PruneHoldAsync(task, settings, root, ct) is { } hold)
                    {
                        _logger.LogInformation("Desktop build-output prune held task {TaskId}: {Reason}", task.Id, hold);
                        if (hold is "live_use" or "live_use_unverified" or "task_changed") await Remember(task, hold, settled: false);
                        continue;
                    }
                    worktrees++;
                    var result = await _prune.RunAsync(task.WorktreePath!, run.Id, TimeSpan.FromHours(settings.PruneMinTerminalHours),
                        execute, Stop, ct);
                    stopped = result.Stopped;
                    var taken = result.Folders.Where(f => f.Taken).ToList();
                    var kept = result.Folders.Where(f => !f.Taken).ToList();
                    var takenBytes = taken.Sum(f => f.Bytes);
                    folders += taken.Count;
                    bytes += takenBytes;
                    if (taken.Count > 0) pruned++;
                    foreach (var folder in kept)
                        skipped[folder.Reason] = skipped.GetValueOrDefault(folder.Reason) + 1;
                    var reason = taken.Count > 0 ? taken[0].Reason : kept.Count > 0 ? kept[0].Reason : "nothing_to_prune";
                    _logger.LogInformation(
                        "Desktop build-output prune {PruneRunId} task={TaskId} reason={Reason} prunedFolders={PrunedFolders} prunedBytes={PrunedBytes} kept={Kept}",
                        run.Id, task.Id, reason, taken.Count, takenBytes, string.Join(", ",
                            kept.Select(f => f.Path + "=" + f.Reason + (f.Detail is null ? "" : $" ({f.Detail})"))));
                    if (stopped is null)
                    {
                        var retry = kept.FirstOrDefault(f => !f.Permanent);
                        await Remember(task, (retry ?? kept.FirstOrDefault())?.Reason ?? reason, settled: retry is null);
                    }
                    if (stopped is null || taken.Count > 0)
                        await RowAsync(run, taken.Count == 0 ? WorktreeResidueCandidateOutcome.Held
                            : execute ? WorktreeResidueCandidateOutcome.Removed : WorktreeResidueCandidateOutcome.Preview,
                            reason, task, null, ct, lane: PruneLane);
                }
                catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
                {
                    // One failing tree never ends the phase.
                    _logger.LogWarning(ex, "Desktop build-output prune of task {TaskId} failed", task.Id);
                    _store.DetachFailedWork();
                    skipped["inspection_error"] = skipped.GetValueOrDefault("inspection_error") + 1;
                    await Remember(task, "inspection_error", settled: false);
                    await RowAsync(run, WorktreeResidueCandidateOutcome.Held, "inspection_error", task, null, ct, lane: PruneLane);
                }
            }
            if (stopped is not null)
            {
                await RowAsync(run, WorktreeResidueCandidateOutcome.Deferred, stopped, null, null, ct, lane: PruneLane);
                break;
            }
        }
        run.FinishedAt = Now();
        await _work.SaveAsync(ct);
        _logger.LogInformation(
            "Desktop build-output prune run {RunId} preview={Preview} worktrees={Worktrees} pruned={Pruned} folders={Folders} bytes={Bytes} skipped={Skipped} elapsedMs={ElapsedMs}{Stopped}",
            run.Id, preview, worktrees, pruned, folders, bytes,
            skipped.Count == 0 ? "none" : string.Join(",", skipped.Select(s => s.Key + "=" + s.Value)),
            (run.FinishedAt.Value - started).TotalMilliseconds, stopped is null ? "" : " stopped=" + stopped);
    }

    /// <summary>The one owner check, on fresh facts, before the tree's first rename. Null means nobody uses it.</summary>
    private async Task<string?> PruneHoldAsync(AgentTask candidate, WorktreeLegacyReleaseSettings settings, string root, CancellationToken ct)
    {
        var fresh = await _store.FindTaskAsync(candidate.Id, ct);
        if (fresh is null) return "task_absent";
        if (Classify(fresh, await Facts.LoadAsync(_store, fresh.Id, ct), settings.PruneMinTerminalHours, root, Now()) is { } reason)
            return reason;
        if (fresh.ConcurrencyToken != candidate.ConcurrencyToken
            || !string.Equals(fresh.WorktreePath, candidate.WorktreePath, StringComparison.Ordinal))
            return "task_changed";
        if (await _store.FindActiveReleaseAsync(fresh.Id, fresh.Attempt, ct) is not null)
            return "release_active";
        if (_admission is null)
            return "live_use_unverified";
        return await _admission.HasLiveUseAsync(fresh.WorktreePath!, FullRef(fresh.WorktreeBranch), fresh.RepoPath, fresh.Id, ct)
            ? "live_use" : null;
    }

    /// <summary><c>Wrote</c>: the candidate filed a release or ran the guarded removal (the pause follows it).
    /// <c>Stopped</c> is set when the switch or the tick budget refused this row after its pre-check; the row is
    /// already written, so the tick breaks without a second deferred row.</summary>
    private sealed record ActOutcome(bool Wrote, bool Filed, bool Retired, string? Stopped = null,
        bool LeaseDeferred = false, long? RemovedPayloadBytes = null);

    private async Task<ActOutcome> ActAsync(WorktreeResidueRun run, AgentTask candidate, WorktreeLegacyReleaseSettings settings,
        string root, bool execute, bool reported, Dictionary<string, WorktreeResidueCandidateCursor> rowCursors,
        Dictionary<string, WorktreeResidueCandidateCursor> taskCursors, bool preview, DateTime tickStarted, CancellationToken ct)
    {
        var stage = "release_failed";
        try
        {
            // I-8 (the CARD-1677 rule): re-read the row and every server fact right before acting.
            var fresh = await _store.FindTaskAsync(candidate.Id, ct);
            var recheck = fresh is null ? "task_absent"
                : ReleaseHold(fresh, await Facts.LoadAsync(_store, fresh.Id, ct), settings, root, tickStarted);
            if (recheck is not null || !string.Equals(fresh!.WorktreePath, candidate.WorktreePath, StringComparison.Ordinal))
            {
                await CursorRowAsync(run, rowCursors, fresh ?? candidate, WorktreeResidueCandidateOutcome.Held,
                    recheck ?? "path_changed", preview, ct);
                return new(false, false, false);
            }

            var release = await _store.FindActiveReleaseAsync(fresh.Id, fresh.Attempt, ct);
            // Review 1dcb8d90 A-3: a release someone else filed is theirs, in a dry run too (never would_release).
            if (release is not null
                && !string.Equals(release.CallerIdentity, TaskWorktreeRetirementService.SystemCallerIdentity, StringComparison.Ordinal))
            {
                await HoldAsync(run, rowCursors, taskCursors, fresh, "release_active_other", settled: false, settings, preview, ct);
                return new(false, false, false);
            }
            // A filed release whose command already started is re-proved by the guarded removal itself; a tree it
            // set aside or half removed must be finished, not held by a pre-check that no longer applies.
            Precheck? check = null;
            if (release is null || release.CommandIntentId is null)
            {
                // Keep the classified revision across both rereads. A fresh eligible row is not
                // permission to release a revision that this tick never classified.
                check = await PrecheckAsync(candidate, reported, ct);
                if (check.Reason is not null)
                {
                    var previous = CheckState.Parse(taskCursors.GetValueOrDefault(CheckCursorKey(fresh.Id)), Fingerprint(fresh));
                    if (!preview && previous?.Reason != check.Reason)
                        _logger.LogInformation(
                            "Desktop legacy release held task {TaskId} path {Path} branch {Branch} head {Head} origin {Origin}: {Reason}",
                            fresh.Id, fresh.WorktreePath, fresh.WorktreeBranch, check.Head ?? "-", check.OriginTip ?? "-", check.Reason);
                    await HoldAsync(run, rowCursors, taskCursors, fresh, check.Reason,
                        settled: check.Reason == "directory_absent" && release is null, settings, preview, ct);
                    return new(false, false, false);
                }
            }

            // CARD-1717 D-1: re-read after the pre-check (and on a command that already started, which skips it)
            // before filing or TryRetire. The captured execute flag keeps a dry tick on would_release.
            var stoppedNow = StopReason(preview, execute, tickStarted);
            if (stoppedNow is not null)
            {
                await RowAsync(run, WorktreeResidueCandidateOutcome.Deferred, stoppedNow, fresh, release?.Id, ct);
                return new(false, false, false, stoppedNow);
            }

            if (DesktopBoundaryAsync is not null) await DesktopBoundaryAsync("before:legacy-action", fresh.Id, ct);
            fresh = await _store.GetTaskAsync(fresh.Id, ct);
            if (DesktopWorkspaceCleanup.Reason(fresh) is { } desktopReason)
            {
                await HoldAsync(run, rowCursors, taskCursors, fresh, desktopReason, settled: false, settings, preview, ct);
                return new(false, false, false);
            }
            if (fresh.ConcurrencyToken != candidate.ConcurrencyToken)
            {
                await HoldAsync(run, rowCursors, taskCursors, fresh, "task_changed", settled: false, settings, preview, ct);
                return new(false, false, false);
            }
            if (DesktopBoundaryAsync is not null) await DesktopBoundaryAsync("unsafe:legacy-action", fresh.Id, ct);
            if (!execute || (reported && !settings.ExecuteNonCodeRetention))
            {
                // Rotate scheduled report-only passes behind unseen tasks. Explicit previews never move the cursor.
                if (!preview)
                    await RecordCheck(taskCursors, fresh, "would_release", settled: false, settings, ct);
                await RowAsync(run, WorktreeResidueCandidateOutcome.Preview, "would_release", fresh, release?.Id, ct);
                return new(false, false, false);
            }

            var filedNow = false;
            if (release is null)
            {
                IReadOnlyList<WorktreeHandoffDispositionDto>? dispositions = fresh.NextStage is null ? null :
                [
                    new WorktreeHandoffDispositionDto(fresh.NextStage, WorktreeHandoffDispositionKind.Superseded, null, null,
                        (reported ? ReportedRelease : "CARD-0824 S4a: terminal >= 48h")
                        + $"; branch {check!.OriginRef} on origin at {check.OriginTip}"),
                ];
                try
                {
                    var dto = await _retirement.ReleaseSystemAsync(fresh.Id,
                        new SystemReleaseRequest(fresh.ConcurrencyToken, check!.Head!, reported ? ReportedRelease : ReleaseReason,
                            dispositions, check.OriginRef), ct);
                    filedNow = true;
                    release = await _store.GetRetirementAsync(dto.Id, ct);
                }
                catch (ConflictException ex)
                {
                    // Each server exclusion has one owner: the service's own code is recorded (masking rule). Review
                    // 4ed13efe A-1: the held state the pre-check found is still current here, so a refused filing backs
                    // off like a pre-check hold (60 min doubling to 24 h) instead of being re-checked every hour.
                    await HoldAsync(run, rowCursors, taskCursors, fresh, ex.Code ?? "release_refused", settled: false, settings, preview, ct);
                    return new(false, false, false);
                }
            }
            stage = "retire_failed";
            WorktreeRemoval removed;
            try
            {
                removed = await _retirement.TryRetireAsync(release, run.Id, ct);
            }
            catch (WorkspaceAdmissionBusyException)
            {
                removed = new(false, false, false, WorkspaceAdmissionBusyException.ProblemCode);
            }
            // Busy work, including a command awaiting finalization, goes behind unseen work without a refusal.
            // Otherwise reset only an existing check cursor after a pass.
            var busy = removed.Residue is "repository_lease_required" or WorkspaceAdmissionBusyException.ProblemCode;
            if (busy || (check is not null && taskCursors.ContainsKey(CheckCursorKey(fresh.Id))))
                await RecordCheck(taskCursors, fresh, "passed", settled: false, settings, ct);
            if (busy)
            {
                await RowAsync(run, WorktreeResidueCandidateOutcome.Deferred, removed.Residue!, fresh, release.Id, ct);
                return new(filedNow, filedNow, false, LeaseDeferred: true);
            }
            var row = new WorktreeResidueRunCandidate();
            if (removed.IsClean)
            {
                var owned = !string.IsNullOrWhiteSpace(fresh.RemoteWorktreePath)
                    && TaskWorktreeRetirementService.MirrorOwnedByRetention(fresh.RunnerId, _retention);
                row = await RowAsync(run, WorktreeResidueCandidateOutcome.Removed, owned ? MirrorOwnedReason : "removed",
                    fresh, release.Id, ct, save: false);
                ClearRetry(taskCursors, fresh.Id);
            }
            else if (removed.Residue is PathTooLong or PathNameUnsupported && !removed.DirectoryGone && !removed.Unregistered && !removed.BranchDeleted)
            {
                // CARD-1714: the guarded removal refused before the move-aside because the no-follow delete cannot
                // open a path that long or so named. Nothing moved; the tree is held (backing off) rather than ending Partial.
                _logger.LogInformation("Desktop legacy release held task {TaskId}: {Reason} {Detail}", fresh.Id, removed.Residue, removed.Detail);
                row = await RowAsync(run, WorktreeResidueCandidateOutcome.Held, removed.Residue, fresh, release.Id, ct, save: false);
                await StampRetry(taskCursors, fresh.Id, removed.Residue, settings, ct);
            }
            else if (removed.Residue is TaskWorktreeRetirementService.LegacyReleaseDisabled
                or TaskWorktreeRetirementService.LegacyReleaseExecuteOff
                or TaskWorktreeRetirementService.LegacyReleasePaced)
            {
                // The executor already refused before any delete. Do not stamp a retry: toggling the switch
                // must not burn MaxRefusedAttempts, and the pending cursor stays as it was.
                row = await RowAsync(run, WorktreeResidueCandidateOutcome.Deferred, removed.Residue, fresh, release.Id, ct, save: false);
            }
            else if (removed.DirectoryGone || removed.Unregistered || removed.BranchDeleted)
            {
                row = await RowAsync(run, WorktreeResidueCandidateOutcome.Partial, removed.Residue ?? "partial", fresh, release.Id, ct, save: false);
                await StampRetry(taskCursors, fresh.Id, removed.Residue ?? "partial", settings, ct);
            }
            else
            {
                row = await RowAsync(run, WorktreeResidueCandidateOutcome.Refused, removed.Residue ?? "refused", fresh, release.Id, ct, save: false);
                await StampRetry(taskCursors, fresh.Id, removed.Residue ?? "refused", settings, ct);
            }
            row.DirectoryRemoved = removed.DirectoryGone;
            row.RegistrationRemoved = removed.Unregistered;
            row.BranchRemoved = removed.BranchDeleted;
            row.RunnerId = fresh.RunnerId;
            await _work.SaveAsync(ct);
            OnRow?.Invoke(fresh.Id);
            // A journal replay can complete the retirement without deleting any files on this pass.
            var bytes = removed.IsClean ? removed.RemovedPayloadBytes : null;
            if (bytes.HasValue)
                _logger.LogInformation(
                    "Desktop legacy release {ReleaseRunId} task={TaskId} runner={RunnerId} removedPayloadBytes={RemovedPayloadBytes}",
                    run.Id, fresh.Id, row.RunnerId, bytes.Value);
            return new(true, filedNow, removed.IsClean, RemovedPayloadBytes: bytes);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            // G-57: one failing row never ends the tick. Whatever the failed unit of work left tracked is dropped
            // so the next row does not replay it; the run, its rows and the cursors stay.
            _logger.LogWarning(ex, "Desktop legacy release of task {TaskId} failed at {Stage}", candidate.Id, stage);
            _store.DetachFailedWork();
            await StampRetry(taskCursors, candidate.Id, stage, settings, ct);
            await RowAsync(run, WorktreeResidueCandidateOutcome.Deferred, stage, candidate, null, ct);
            return new(false, false, false);
        }
    }

    /// <summary>
    /// T-D-3: the policy's own read-only proof before it files. The guarded removal re-proves each fact under the
    /// lease, so the two are independent guards. Dirty, unpushed and unverifiable trees are never filed.
    /// </summary>
    private sealed record Precheck(string? Reason, string? Head = null, string? OriginRef = null, string? OriginTip = null);

    private async Task<Precheck> PrecheckAsync(AgentTask task, bool reported, CancellationToken ct)
    {
        if (DesktopBoundaryAsync is not null) await DesktopBoundaryAsync("before:legacy-precheck", task.Id, ct);
        var current = await _store.GetTaskAsync(task.Id, ct);
        if (DesktopWorkspaceCleanup.Reason(current) is { } desktopReason) return new(desktopReason);
        if (current.ConcurrencyToken != task.ConcurrencyToken) return new("task_changed");
        if (DesktopBoundaryAsync is not null) await DesktopBoundaryAsync("unsafe:legacy-precheck", task.Id, ct);
        var path = task.WorktreePath!;
        try
        {
            FileAttributes attributes;
            try { attributes = File.GetAttributes(path); }
            catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException) { return new("directory_absent"); }
            // G-39: a link at the leaf is refused before filing (LinkTarget alone reads null on a readlink error).
            if (attributes.HasFlag(FileAttributes.ReparsePoint) || new DirectoryInfo(path).LinkTarget is not null)
                return new("reparse_point");
            if (!attributes.HasFlag(FileAttributes.Directory))
                return new("directory_absent");
            // G-45: a linked worktree has a .git FILE and is not the first registration (the main working tree).
            var dotGit = Path.Combine(path, ".git");
            if (!File.Exists(dotGit) || File.GetAttributes(dotGit).HasFlag(FileAttributes.ReparsePoint))
                return new("main_worktree");
            var registrations = await _git.RegistrationsAsync(task.RepoPath ?? "", ct);
            var index = registrations.ToList().FindIndex(r => PathsEqual(r.Path, path));
            if (index <= 0)
                return new(index == 0 ? "main_worktree" : "unregistered");

            // G-25/G-26: tracked and untracked changes both count. Debug 52410842: git status exits 0 with nothing
            // listed under a directory it cannot open (past MAX_PATH, unreadable) and only warns, so the listing
            // proves clean only with core.longpaths (Git for Windows) and a silent stderr; a warning holds the tree.
            var status = await _git.StatusWithStandardErrorAsync(path,
                ["-c", "core.longpaths=true", "status", "--porcelain=v1", "-z", "--untracked-files=all", "--ignore-submodules=none"], ct);
            if (!status.Succeeded || status.Output.Length != 0)
                return new("source_dirty");
            if (status.WroteStandardError)
                return new("status_untrusted");
            var headSha = await ResolveOrNullAsync(_git.Open(path), "HEAD", ct);
            var source = FullRef(task.WorktreeBranch);
            var repository = _git.Open(task.RepoPath!);
            var branchSha = await ResolveOrNullAsync(repository, source, ct);
            if (headSha is null || branchSha is null || !string.Equals(headSha, branchSha, StringComparison.Ordinal))
                return new("source_changed", headSha);

            // G-27/G-28/G-32: the own origin branch when origin names it, else the merge target; an absent branch is
            // never "pushed", and any read failure fails closed.
            var target = FullRef(string.IsNullOrWhiteSpace(task.MergeTargetRef)
                ? (string.IsNullOrWhiteSpace(_gitSettings.DefaultBranch) ? "master" : _gitSettings.DefaultBranch)
                : task.MergeTargetRef);
            var rescue = TaskWorktreeRetirementService.RescueRef(task.Id);
            var listed = await _git.RunAsync(task.RepoPath!, ["ls-remote", "origin", source, target, rescue], ct);
            if (!listed.Succeeded)
                return new("remote_unverified", headSha);
            var tips = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var line in listed.Output.Split('\n', StringSplitOptions.RemoveEmptyEntries))
            {
                var parts = line.TrimEnd('\r').Split('\t');
                if (parts.Length != 2 || !GitObjectId.IsFull(parts[0]) || string.IsNullOrWhiteSpace(parts[1])
                    || !tips.TryAdd(parts[1], parts[0]))
                    return new("remote_unverified", headSha);
            }
            async Task<Precheck> CheckRefAsync(string originRef, CancellationToken token)
            {
                // Only compare objects already available locally. A rescue needs exact equality, never a fetch.
                if (!tips.TryGetValue(originRef, out var tip)) return new("unpushed", headSha, originRef);
                if (tip == headSha) return new(null, headSha, originRef, tip);
                if (await ResolveOrNullAsync(repository, tip, token) is null)
                    return new("remote_unverified", headSha, originRef, tip);
                try
                {
                    var contains = await repository.IsAncestorAsync(headSha, tip, token);
                    return new(contains ? null : "unpushed", headSha, originRef, tip);
                }
                catch (GitCommandException) { return new("remote_unverified", headSha, originRef, tip); }
            }

            var published = await CheckRefAsync(tips.ContainsKey(source) ? source : target, ct);
            if (published.Reason is not null)
            {
                if (tips.GetValueOrDefault(rescue) != headSha) return published;
                if (!reported) return new(null, headSha, rescue, headSha);
            }
            if (!reported) return published;

            // A release fences the path against a later land. Pin the merge target for guarded removal too.
            var merged = published.OriginTip == tips.GetValueOrDefault(target)
                ? published with { OriginRef = target } : await CheckRefAsync(target, ct);
            return merged.Reason == "unpushed" ? merged with { Reason = "land_pending" } : merged;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or TimeoutException)
        {
            return new("inspection_error");
        }
    }

    private static bool UsesRunnerRetention(AgentTask task, WorktreeLegacyReleaseSettings settings, DateTime tickStarted) =>
        settings.UseRunnerRetentionForNonCode
        && task.Role is AgentTaskRole.Plan or AgentTaskRole.Review or AgentTaskRole.Investigate or AgentTaskRole.TestDesign
        && task.CompletedAt is { } completed && tickStarted - completed < TimeSpan.FromHours(settings.MinTerminalHours);

    private string? ReleaseHold(AgentTask task, Facts facts, WorktreeLegacyReleaseSettings settings, string root, DateTime tickStarted)
    {
        if (!UsesRunnerRetention(task, settings, tickStarted))
            return Classify(task, facts, settings.MinTerminalHours, root, tickStarted);

        int hours;
        try { hours = Math.Max(RunnerWorktreeRetentionSettings.DefaultMinTerminalHours, _retention.CurrentValue.MinTerminalHours); }
        catch (OptionsValidationException) { return "retention_invalid"; }
        var reason = Classify(task, facts, hours, root, tickStarted);
        if (reason is not null) return reason;
        if (string.IsNullOrWhiteSpace(task.Result)) return "report_missing";
        if (task.NextStage == PipelineHandoffKind.Land) return "land_pending";
        if (task.SourceLandingOperationId is not null || task.RepairSourceTaskId is not null
            || !DelegateBranchName.IsOwned(task.WorktreeBranch, task.Id)) return "outside_scope";
        return null;
    }

    /// <summary>The server facts, in reason order. Null means the task may be pre-checked.</summary>
    private static string? Classify(AgentTask task, Facts facts, int minTerminalHours, string root, DateTime now)
    {
        if (DesktopWorkspaceCleanup.Reason(task) is { } desktopReason) return desktopReason;
        // G-13: Blocked is not terminal (§8).
        if (!Terminal.Contains(task.Status))
            return "live_owner";
        // G-11/G-12: >= the phase's hours (MinTerminalHours, or PruneMinTerminalHours for the prune), and a null CompletedAt is the age floor's refusal.
        if (task.CompletedAt is not { } completed || (now - completed).TotalHours < minTerminalHours)
            return "settling";
        var path = task.WorktreePath ?? "";
        // G-37: control characters are refused before any pattern sees the name.
        if (WorkspaceRetentionNames.HasControlCharacter(path) || WorkspaceRetentionNames.HasControlCharacter(task.WorktreeBranch))
            return WorkspaceRetentionCodes.NameControlCharacter;
        // G-38: a relative or non-normalized path (`..`) is outside the root before any name is read.
        if (!Normalized(path))
            return "outside_root";
        var leaf = Path.GetFileName(Path.TrimEndingDirectorySeparator(path));
        // G-42 (L-9): a runner workspace slot leaf belongs to the slot pool.
        if (leaf.StartsWith("ws-", StringComparison.Ordinal))
            return "slot_managed";
        if (!IsLegacyLeaf(leaf, task.Id.ToString("N")[..8]))
            return "leaf_mismatch";
        if (!DirectChildOfRoot(path, root))
            return "outside_root";
        // G-43: a leased runner slot keeps the task's desktop half.
        if (task.RemoteWorkspaceSlotId is not null && task.RemoteWorkspaceSlotReleasedAt is null)
            return "slot_leased";
        if (task.LandRequestedAt is not null || task.LandStartedAt is not null || facts.PendingLand.Contains(task.Id))
            return "land_pending";
        if (facts.SyncDebt.Contains(task.Id))
            return "sync_debt";
        if (facts.OpenTasks.Any(t => t.Id != task.Id && PathsEqual(t.WorktreePath, task.WorktreePath)))
            return "path_shared";
        if ((task.AgentSessionId is { } bound && facts.LiveSessions.Contains(bound)) || facts.LiveSessionTasks.Contains(task.Id))
            return "live_session";
        // G-19: the system never sets MissingReportReviewed.
        if (string.IsNullOrWhiteSpace(task.Result) && !TaskWorktreeRetirementService.CanReleaseWithoutReport(task))
            return "report_missing";
        // G-20/G-21 (T-D-5): deleting the local branch could break a dependent's worktree creation. Review 1dcb8d90 D-1:
        // a queued task names its base only in WorktreeBaseRequestedRef (delegate --start-ref) or
        // RequestedWorktreeBaseTaskId until it is provisioned.
        // Review 4ed13efe A-3: both base fields go through the one normaliser, which holds on every reading git could give.
        // CARD-2696: an open Review or verification of this task still reads its tree.
        var branch = BranchName(task.WorktreeBranch);
        if (facts.OpenTasks.Any(t => t.Id != task.Id
                && (t.ParentTaskId == task.Id || t.FollowUpOfTaskId == task.Id || t.RequestedWorktreeBaseTaskId == task.Id
                    || t.ReviewSubjectTaskId == task.Id || t.VerificationSubjectTaskId == task.Id
                    || (branch.Length > 0 && (NamesBranch(t.WorktreeBaseRef, branch) || NamesBranch(t.WorktreeBaseRequestedRef, branch))))))
            return "dependent_open";
        return null;
    }

    private string? StopReason(bool preview, bool execute, DateTime tickStarted)
    {
        var read = ReadSettings(_settings, _logger);
        // G-2/G-3: re-read before each row. The preview runs while disabled, so only its budget stops it.
        if (!preview && !read.Enabled)
            return "tick_stopped_disabled";
        if (execute && read.Settings?.Execute != true)
            return "tick_stopped_execute_off";
        var minutes = read.Settings?.MaxTickMinutes ?? 1;
        return Now() - tickStarted >= TimeSpan.FromMinutes(minutes) ? "tick_budget_exhausted" : null;
    }

    /// <summary>Inserts a cursor this tick has not seen, or takes the row already stored for that key.</summary>
    private async Task<WorktreeResidueCandidateCursor> InsertAbsentCursorAsync(
        Dictionary<string, WorktreeResidueCandidateCursor> cursors, string key, CancellationToken ct)
    {
        if (BeforeAbsentCursorInsertAsync is not null)
            await BeforeAbsentCursorInsertAsync(key, ct);
        var cursor = await _store.AddOrLoadCursorAsync(
            new WorktreeResidueCandidateCursor { Id = Guid.NewGuid(), CandidateKey = key, LastEvaluatedAt = Now() }, ct);
        cursors[key] = cursor;
        return cursor;
    }

    /// <summary>
    /// The CARD-1446 cursor rule for a Held or over-cap row: an unchanged one is not rewritten (nor its cursor touched,
    /// review 1dcb8d90 D-2) on a scheduled tick. A preview writes every row and reads no row cursor.
    /// </summary>
    private async Task CursorRowAsync(WorktreeResidueRun run, Dictionary<string, WorktreeResidueCandidateCursor> cursors,
        AgentTask task, WorktreeResidueCandidateOutcome outcome, string reason, bool writeAll, CancellationToken ct)
    {
        if (!writeAll)
        {
            var key = RowCursorKey(task.Id);
            var outcomeKey = Lane + "|" + outcome + "|" + reason;
            cursors.TryGetValue(key, out var cursor);
            if (string.Equals(cursor?.LastOutcomeKey, outcomeKey, StringComparison.Ordinal))
            {
                run.Candidates++;
                if (outcome == WorktreeResidueCandidateOutcome.Held) run.Held++;
                else if (outcome == WorktreeResidueCandidateOutcome.Deferred) run.Deferred++;
                return;
            }
            if (cursor is null)
                cursor = await InsertAbsentCursorAsync(cursors, key, ct);
            cursor.LastOutcomeKey = outcomeKey;
            cursor.LastEvaluatedAt = Now();
        }
        await RowAsync(run, outcome, reason, task, null, ct);
    }

    /// <summary>D-2: a pre-check or filing hold; remembered (backoff or settled) on a scheduled tick, never by a preview.</summary>
    private async Task HoldAsync(WorktreeResidueRun run, Dictionary<string, WorktreeResidueCandidateCursor> rowCursors,
        Dictionary<string, WorktreeResidueCandidateCursor> taskCursors, AgentTask task, string reason, bool settled,
        WorktreeLegacyReleaseSettings settings, bool preview, CancellationToken ct)
    {
        if (!preview) await RecordCheck(taskCursors, task, reason, settled, settings, ct);
        await CursorRowAsync(run, rowCursors, task, WorktreeResidueCandidateOutcome.Held, reason, preview, ct);
    }

    /// <summary>
    /// D-2: <c>check|&lt;kind&gt;|&lt;repeats&gt;|&lt;fingerprint&gt;|&lt;reason&gt;</c>. A hold backs off
    /// <c>RefusedRecheckMinutes x 2^(repeats - 1)</c>, at most <c>RefusedRecheckMaxHours</c>; a settled hold (a missing
    /// directory) has no recheck time; a passed or dry check only moves the task behind the never-checked ones.
    /// The fingerprint voids the state when the task's facts change.
    /// </summary>
    private async Task RecordCheck(Dictionary<string, WorktreeResidueCandidateCursor> cursors, AgentTask task, string reason,
        bool settled, WorktreeLegacyReleaseSettings settings, CancellationToken ct, string? cursorKey = null)
    {
        var key = cursorKey ?? CheckCursorKey(task.Id);
        if (!cursors.TryGetValue(key, out var cursor))
            cursor = await InsertAbsentCursorAsync(cursors, key, ct);
        var fingerprint = Fingerprint(task);
        var bounded = reason.Length <= 80 ? reason : reason[..80];
        var held = reason is not ("passed" or "would_release");
        var previous = CheckState.Parse(cursor, fingerprint);
        var repeats = !held || settled ? 0 : previous is { Kind: CheckState.Held } ? Math.Min(previous.Repeats + 1, 30) : 1;
        var kind = settled ? CheckState.Settled : held ? CheckState.Held : CheckState.Checked;
        cursor.LastOutcomeKey = string.Join('|', "check", kind,
            repeats.ToString(System.Globalization.CultureInfo.InvariantCulture), fingerprint, bounded);
        cursor.LastEvaluatedAt = Now();
        cursor.NotBefore = kind == CheckState.Held
            ? Now().AddMinutes(Math.Min(settings.RefusedRecheckMinutes * Math.Pow(2, repeats - 1), settings.RefusedRecheckMaxHours * 60.0))
            : null;
    }

    private sealed record CheckState(string Kind, int Repeats, string Reason, DateTime Last, DateTime? NotBefore)
    {
        public const string Held = "held";
        public const string Settled = "settled";
        public const string Checked = "checked";

        /// <summary>Null when there is no state or it was recorded for other task facts.</summary>
        public static CheckState? Parse(WorktreeResidueCandidateCursor? cursor, string fingerprint)
        {
            var parts = cursor?.LastOutcomeKey?.Split('|', 5);
            if (parts is not { Length: 5 } || parts[0] != "check" || parts[3] != fingerprint
                || parts[1] is not (Held or Settled or Checked)
                || !int.TryParse(parts[2], System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var repeats))
                return null;
            return new CheckState(parts[1], repeats, parts[4], cursor!.LastEvaluatedAt, cursor.NotBefore);
        }
    }

    /// <summary>The task facts a pre-check answer was given for (the CARD-1677 send fingerprint shape).</summary>
    private static string Fingerprint(AgentTask task)
    {
        var facts = string.Join("\n", task.Status, task.Attempt, task.CompletedAt?.ToString("O") ?? "-",
            task.WorktreePath ?? "-", task.WorktreeBranch ?? "-", task.DesktopWorkspaceKind, task.TaskRefWorkspaceBindingId);
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(facts)))[..16].ToLowerInvariant();
    }

    private static bool DirectoryMissing(string path)
    {
        try
        {
            File.GetAttributes(path);
            return false;
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            // Unreadable is not missing: the budgeted pre-check decides.
            return false;
        }
    }

    private static DateTime Max(DateTime left, DateTime right) => left > right ? left : right;

    private async Task<WorktreeResidueRunCandidate> RowAsync(WorktreeResidueRun run, WorktreeResidueCandidateOutcome outcome,
        string reason, AgentTask? task, Guid? retirementId, CancellationToken ct, bool save = true, string lane = Lane)
    {
        var row = new WorktreeResidueRunCandidate
        {
            Id = Guid.NewGuid(), RunId = run.Id, Lane = lane, Outcome = outcome.ToString(), ReasonCode = reason,
            TaskId = task?.Id, RetirementId = retirementId, Path = task?.WorktreePath, Branch = task?.WorktreeBranch,
            TaskAttempt = task?.Attempt, EvaluatedAt = Now(),
        };
        run.Candidates++;
        switch (outcome)
        {
            case WorktreeResidueCandidateOutcome.Held: run.Held++; break;
            case WorktreeResidueCandidateOutcome.Removed: run.Removed++; run.ActionsAccepted++; break;
            case WorktreeResidueCandidateOutcome.Refused: run.Refused++; run.ActionsAccepted++; break;
            case WorktreeResidueCandidateOutcome.Partial: run.Partial++; run.ActionsAccepted++; break;
            case WorktreeResidueCandidateOutcome.Deferred: run.Deferred++; break;
        }
        _store.AddRunCandidate(row);
        if (save)
        {
            await _work.SaveAsync(ct);
            OnRow?.Invoke(task?.Id ?? Guid.Empty);
        }
        return row;
    }

    /// <summary>T-D-4: <c>retry|&lt;count&gt;|&lt;reason&gt;</c>; NotBefore = now + min(60 x 2^(count-1) min, 24 h).</summary>
    private async Task StampRetry(Dictionary<string, WorktreeResidueCandidateCursor> cursors, Guid taskId, string reason,
        WorktreeLegacyReleaseSettings settings, CancellationToken ct)
    {
        var key = RetryCursorKey(taskId);
        if (!cursors.TryGetValue(key, out var cursor))
            cursor = await InsertAbsentCursorAsync(cursors, key, ct);
        var count = Math.Min((RetryState.Parse(cursor)?.Count ?? 0) + 1, 1000);
        var minutes = Math.Min(settings.RefusedRecheckMinutes * Math.Pow(2, Math.Min(count - 1, 30)),
            settings.RefusedRecheckMaxHours * 60.0);
        var bounded = reason.Length <= 80 ? reason : reason[..80];
        cursor.LastOutcomeKey = "retry|" + count.ToString(System.Globalization.CultureInfo.InvariantCulture) + "|" + bounded;
        cursor.LastEvaluatedAt = Now();
        cursor.NotBefore = Now().AddMinutes(minutes);
    }

    private static void ClearRetry(Dictionary<string, WorktreeResidueCandidateCursor> cursors, Guid taskId)
    {
        if (!cursors.TryGetValue(RetryCursorKey(taskId), out var cursor)) return;
        cursor.LastOutcomeKey = "retired";
        cursor.NotBefore = null;
    }

    private sealed record RetryState(int Count, DateTime Last, DateTime? NotBefore)
    {
        public static RetryState? Parse(WorktreeResidueCandidateCursor? cursor)
        {
            var parts = cursor?.LastOutcomeKey?.Split('|', 3);
            if (parts is not { Length: 3 } || parts[0] != "retry"
                || !int.TryParse(parts[1], System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var count))
                return null;
            return new RetryState(count, cursor!.LastEvaluatedAt, cursor.NotBefore);
        }
    }

    private async Task<Dictionary<string, WorktreeResidueCandidateCursor>> LoadCursorsAsync(List<string> keys, CancellationToken ct)
    {
        var cursors = new Dictionary<string, WorktreeResidueCandidateCursor>(StringComparer.Ordinal);
        if (keys.Count == 0) return cursors;
        foreach (var chunk in keys.Chunk(1000))
            foreach (var cursor in await _store.ListCursorsAsync(chunk, ct))
                cursors[cursor.CandidateKey] = cursor;
        return cursors;
    }

    /// <summary>The batch-loaded server facts (all candidates at once; one task for the pre-act re-read).</summary>
    private sealed record Facts(HashSet<Guid> PendingLand, HashSet<Guid> SyncDebt, List<DesktopLegacyOpenTaskRow> OpenTasks,
        HashSet<Guid> LiveSessions, HashSet<Guid> LiveSessionTasks)
    {
        public static async Task<Facts> LoadAsync(IDesktopLegacyReleaseStore store, Guid? taskId, CancellationToken ct)
        {
            var land = await store.ListPendingLandTaskIdsAsync(taskId, ct);
            var debt = await store.ListUnpaidSyncDebtTaskIdsAsync(taskId, ct);
            var open = await store.ListOpenTasksAsync(ct);
            var live = await store.ListLiveSessionIdsAsync(ct);
            var liveTasks = live.Count == 0 ? [] : await store.ListLiveSessionTaskIdsAsync(live, taskId, ct);
            return new([.. land], [.. debt], open, [.. live], [.. liveTasks]);
        }
    }

    private static bool Normalized(string path)
    {
        if (!Path.IsPathFullyQualified(path)) return false;
        try
        {
            return string.Equals(Path.TrimEndingDirectorySeparator(Path.GetFullPath(path)), Path.TrimEndingDirectorySeparator(path), Comparison);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return false;
        }
    }

    /// <summary>G-38: the normalized path must be the recorded path and a direct child of the managed root.</summary>
    private static bool DirectChildOfRoot(string path, string root)
    {
        if (string.IsNullOrWhiteSpace(root) || !Normalized(path)) return false;
        try
        {
            var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
            return string.Equals(Path.GetDirectoryName(full), Path.TrimEndingDirectorySeparator(root), Comparison);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return false;
        }
    }

    internal string ResolveRoot() => Path.TrimEndingDirectorySeparator(WorktreeRoots.ResolveOrEmpty(_gitSettings));

    private static StringComparison Comparison =>
        OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    private static bool PathsEqual(string? left, string? right)
    {
        if (string.IsNullOrWhiteSpace(left) || string.IsNullOrWhiteSpace(right)) return false;
        try
        {
            return string.Equals(Path.TrimEndingDirectorySeparator(Path.GetFullPath(left)),
                Path.TrimEndingDirectorySeparator(Path.GetFullPath(right)), Comparison);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return false;
        }
    }

    /// <summary>A read that cannot name the commit is the same refusal as an absent one.</summary>
    private static async Task<string?> ResolveOrNullAsync(IGitRepository repository, string reference, CancellationToken ct)
    {
        try { return await repository.ResolveCommitAsync(reference, ct); }
        catch (GitCommandException) { return null; }
    }

    private static string FullRef(string? value) => string.IsNullOrWhiteSpace(value) ? "refs/heads/master"
        : value.StartsWith("refs/", StringComparison.Ordinal) ? value : "refs/heads/" + value;

    private static readonly string[] BranchPrefixes = ["refs/heads/", "heads/", "refs/remotes/origin/", "remotes/origin/", "origin/"];

    /// <summary>The task's own branch as a local branch name.</summary>
    private static string BranchName(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return "";
        return value.StartsWith("refs/heads/", StringComparison.Ordinal) ? value["refs/heads/".Length..] : value;
    }

    /// <summary>
    /// Review 4ed13efe A-3 (CARD-1701): whether a recorded start or base ref, in any spelling git resolves, may name the
    /// local <paramref name="branch"/>. A branch name never holds <c>^</c>, <c>~</c>, <c>:</c> or <c>@{</c>
    /// (check-ref-format), so each starts a revision suffix (<c>^{commit}</c>, <c>^0</c>, <c>~0</c>, <c>@{u}</c>) and is cut
    /// off. The rest matches with or without one leading <c>refs/heads/</c>, <c>heads/</c> or (conservatively, as before)
    /// an origin remote-tracking prefix, ignoring case: a Windows loose-ref store resolves a ref case-insensitively.
    /// Every doubtful reading holds the tree, so a dependent can never lose its local base branch.
    /// </summary>
    internal static bool NamesBranch(string? value, string branch)
    {
        if (string.IsNullOrWhiteSpace(value)) return false;
        var name = value.Trim();
        var cut = name.IndexOfAny(['^', '~', ':']);
        var reflog = name.IndexOf("@{", StringComparison.Ordinal);
        if (reflog >= 0 && (cut < 0 || reflog < cut)) cut = reflog;
        if (cut >= 0) name = name[..cut];
        if (string.Equals(name, branch, StringComparison.OrdinalIgnoreCase)) return true;
        foreach (var prefix in BranchPrefixes)
            if (name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)
                && string.Equals(name[prefix.Length..], branch, StringComparison.OrdinalIgnoreCase))
                return true;
        return false;
    }

    private DateTime Now() => _clock.GetUtcNow().UtcDateTime;

    /// <summary>
    /// CARD-1708: in each repository a system release ran in, delete the salvage refs whose own reflog is at least
    /// <c>SalvageRefRetentionDays</c> old. Review 9222cb00 B-2: only under the repository lease the release holds, and
    /// only the refs of a task whose every release is Complete and finished at least the retention ago (read under that
    /// lease); an unfinished or retried release keeps its refs. B-3: the switch is re-read before every delete; its
    /// refusal is returned and nothing more is deleted. A younger ref, or one without a readable time, is kept; a busy
    /// lease skips the repository and a failure is logged.
    /// </summary>
    private async Task<string?> PruneSalvageAsync(WorktreeLegacyReleaseSettings settings, DateTime tickStarted,
        CancellationToken ct)
    {
        var keep = TimeSpan.FromDays(settings.SalvageRefRetentionDays);
        Func<CancellationToken, Task<string?>> live = _ => Task.FromResult(StopReason(false, true, tickStarted));
        var repositories = await _store.ListSystemReleaseRepositoriesAsync(ct);
        foreach (var repository in repositories.Where(Directory.Exists).Order(StringComparer.Ordinal))
        {
            if (await live(ct) is { } refused) return refused;
            try
            {
                await using var lease = await _leases.TryAcquireAsync(repository,
                    new RepositoryLeaseOwnerTag(null, RepositoryLeasePurposes.SalvagePrune), ct);
                if (lease is null)
                {
                    _logger.LogInformation("Desktop legacy release kept the salvage refs in {Repository}: repository lease busy", repository);
                    continue;
                }
                var cutoff = Now() - keep;
                var releases = await _store.ListSystemReleaseStatesAsync(repository, ct);
                var prunable = releases.GroupBy(r => r.TaskId)
                    .Where(g => g.All(r => r.State == WorktreeRetirementState.Complete
                        && r.RetirementCompletedAt is { } done && done <= cutoff))
                    .Select(g => WorktreeReflogSalvage.Scope(g.Key)).ToHashSet(StringComparer.Ordinal);
                var (pruned, stopped) = await WorktreeReflogSalvage.PruneAsync(_git, repository, Now(), keep, prunable, live, ct);
                if (pruned > 0)
                    _logger.LogInformation("Desktop legacy release pruned {Count} salvage ref(s) in {Repository}", pruned, repository);
                if (stopped is not null) return stopped;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or TimeoutException)
            {
                _logger.LogWarning(ex, "Desktop legacy release could not prune salvage refs in {Repository}", repository);
            }
        }
        return null;
    }
}
