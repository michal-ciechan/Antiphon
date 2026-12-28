using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Exceptions;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Enums;
using Microsoft.Extensions.Options;

namespace Antiphon.Server.Application.Services;

/// <summary>
/// CARD-0328 S3: classify leftover delegate (legacy or card/stage) worktrees, directories, and branches
/// against <c>AgentTasks</c>. Removes <see cref="WorktreeResidueLabel.Eligible"/> rows only when
/// <c>WorktreeResidue:Execute</c> is true.
/// </summary>
public sealed class WorktreeResidueSweepService
{
    private const string SetAsidePresent = "set_aside_present";

    private static readonly AgentTaskStatus[] LiveStatuses =
    [
        AgentTaskStatus.Queued,
        AgentTaskStatus.Dispatched,
        AgentTaskStatus.Working,
        AgentTaskStatus.Blocked
    ];

    private readonly IWorktreeResidueSweepStore _store;
    private readonly IUnitOfWork _unitOfWork;
    private readonly IWorktreeManager _worktrees;
    private readonly WorktreeResidueSettings _settings;
    private readonly GitSettings _git;
    private readonly TimeProvider _clock;
    private readonly ILogger<WorktreeResidueSweepService> _logger;
    private readonly TaskWorktreeRetirementService? _retirement;
    private readonly AgentTaskLandService? _lands;
    private readonly IWorkspaceReservationJournal? _reservations;
    private readonly UnclaimedWorktreeCreationCleanup? _creations;
    internal Func<string, Guid, CancellationToken, Task>? DesktopBoundaryAsync { get; set; }

    public WorktreeResidueSweepService(
        IWorktreeResidueSweepStore store,
        IUnitOfWork unitOfWork,
        IWorktreeManager worktrees,
        IOptions<WorktreeResidueSettings> settings,
        IOptions<GitSettings> git,
        TimeProvider clock,
        ILogger<WorktreeResidueSweepService> logger,
        TaskWorktreeRetirementService? retirement = null,
        AgentTaskLandService? lands = null,
        IWorkspaceReservationJournal? reservations = null,
        UnclaimedWorktreeCreationCleanup? creations = null)
    {
        _store = store;
        _unitOfWork = unitOfWork;
        _worktrees = worktrees;
        _settings = settings.Value;
        _git = git.Value;
        _clock = clock;
        _logger = logger;
        _retirement = retirement;
        _lands = lands;
        _reservations = reservations;
        _creations = creations;
    }

    public Task<WorktreeResidueRunDto> PreviewAsync(Guid? projectId, Guid? boardId, CancellationToken ct) =>
        PersistRunAsync(execute: false, preview: true, projectId, boardId, ct);

    public async Task<WorktreeResidueResult> RunAsync(CancellationToken cancellationToken)
    {
        if (_retirement is not null)
        {
            var dto = await PersistRunAsync(_settings.Execute, preview: false, null, null, cancellationToken);
            return ToLegacyResult(dto);
        }

        var started = _clock.GetUtcNow();
        var utcNow = started.UtcDateTime;
        var defaultBranch = string.IsNullOrWhiteSpace(_git.DefaultBranch) ? "master" : _git.DefaultBranch;

        var tasks = await LoadTasksAsync(cancellationToken);
        var extraRepos = tasks
            .Select(t => t.RepoPath)
            .Where(p => !string.IsNullOrWhiteSpace(p))
            .Select(p => p!)
            .Distinct(PathComparer)
            .ToList();

        var scan = await _worktrees.ScanResidueCandidatesAsync(extraRepos, cancellationToken);
        var facts = new List<WorktreeResidueFacts>(scan.Count);
        var recordedWithoutCheckout = new List<WorktreeResidueRow>();
        foreach (var entry in scan)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (entry.IsSetAside)
            {
                recordedWithoutCheckout.Add(new(entry.Path, "", null, defaultBranch, null, null,
                    WorktreeResidueLabel.Unknown, "Unknown", SetAsidePresent, Keep: true));
                continue;
            }
            var task = MatchTask(entry, tasks);
            if (task is not null && (task.DesktopWorkspaceKind != DesktopWorkspaceKind.Checkout || task.TaskRefWorkspaceBindingId is not null))
            {
                recordedWithoutCheckout.Add(new(entry.Path, entry.Branch, entry.RepoPath, task.MergeTargetRef ?? defaultBranch,
                    task.Id, task.Status, WorktreeResidueLabel.Unknown,
                    task.DesktopWorkspaceKind == DesktopWorkspaceKind.RefOnly ? "RefOnly" : "WorkspaceHeld",
                    "desktop_not_required; binding=" + task.TaskRefWorkspaceBindingId, Keep: true));
                continue;
            }
            var target = task?.MergeTargetRef;
            if (string.IsNullOrWhiteSpace(target))
                target = defaultBranch;
            var repo = FirstNonEmpty(entry.RepoPath, task?.RepoPath);
            var git = await _worktrees.InspectResidueAsync(
                repo, entry.Path, entry.Branch, target, cancellationToken);
            facts.Add(new WorktreeResidueFacts(
                entry.Path,
                entry.Branch,
                repo,
                target,
                task,
                entry.DirectoryExists,
                git.BranchExists,
                git.IsAncestor,
                git.AheadCount,
                git.HasTrackedModifications,
                git.HasUntrackedModifications));
        }

        var classified = Classify(facts, _settings, utcNow).Concat(recordedWithoutCheckout).ToList();
        var rows = new List<WorktreeResidueRow>(classified.Count);
        var removed = 0;

        foreach (var row in classified)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (_settings.Execute && row.Label == WorktreeResidueLabel.Eligible)
            {
                var acted = await TryRemoveEligibleAsync(row, cancellationToken);
                rows.Add(acted);
                if (acted.Residue is null && !acted.Keep)
                    removed++;
            }
            else
            {
                rows.Add(row);
            }
        }

        var counts = Count(rows, removed);
        return new WorktreeResidueResult(
            started,
            _clock.GetUtcNow() - started,
            _settings.Execute,
            counts,
            rows,
            rows.Where(r => r.Keep).ToList(),
            removed);
    }

    private async Task<WorktreeResidueRunDto> PersistRunAsync(
        bool execute, bool preview, Guid? projectId, Guid? boardId, CancellationToken ct)
    {
        await ReconcileReservationsAsync(ct);
        var now = _clock.GetUtcNow().UtcDateTime;
        var run = new Domain.Entities.WorktreeResidueRun
        {
            Id = Guid.NewGuid(),
            StartedAt = now,
            Execute = execute && !preview,
            Preview = preview,
            ActionBudget = Math.Max(0, _settings.MaxActionsPerRun),
            ProjectId = projectId,
            BoardId = boardId,
        };
        _store.AddRun(run);
        await _unitOfWork.SaveAsync(ct);

        var tasks = await _store.LoadWorktreeTasksAsync(ct);
        if (projectId is Guid pid)
            tasks = tasks.Where(t => t.ProjectId == pid).ToList();

        var extraRepos = tasks.Select(t => t.RepoPath).Where(p => !string.IsNullOrWhiteSpace(p)).Select(p => p!)
            .Distinct(PathComparer).ToList();
        var scan = await _worktrees.ScanResidueCandidatesAsync(extraRepos, ct);
        // CARD-1446 D-4 (S4c): an Abandoned cleanup has left the lane; only an explicit -Land retries it.
        var landings = await _store.LoadCleanupLandingsAsync(ct);
        var landingKeys = landings.Select(o => PublicationLanePolicy.CursorKey(o.Id)).ToList();
        // CARD-1446 D-5 (S5): one cursor per candidate (task:<id:N>, landing:<opId:N>) carries the pacing
        // columns and LastOutcomeKey, the last non-preview verdict that decides whether a Held row is rewritten.
        var cursors = await LoadCursorsAsync(tasks.Select(t => TaskCursorKey(t.Id)).Concat(landingKeys).ToList(), ct);
        var rows = 0;
        var landingIds = landings.Select(o => o.Id).ToList();
        var queuedOutcome = nameof(WorktreeResidueCandidateOutcome.Queued);
        var queuedBefore = landingIds.Count == 0 ? new Dictionary<Guid, int>()
            : await _store.CountQueuedRetriesAsync(landingIds, queuedOutcome, ct);
        var releases = await _store.LoadActiveRetirementsAsync(ct);

        var actions = 0;
        foreach (var task in tasks.OrderBy(t => t.CompletedAt ?? t.CreatedAt).ThenBy(t => t.Id))
        {
            ct.ThrowIfCancellationRequested();
            var release = releases.FirstOrDefault(r => r.TaskId == task.Id && r.TaskAttempt == task.Attempt);
            var taskCursorKey = TaskCursorKey(task.Id);
            var outcome = WorktreeResidueCandidateOutcome.Held;
            var code = "release_required";
            if (DesktopBoundaryAsync is not null) await DesktopBoundaryAsync("before:residue-settled", task.Id, ct);
            if (DesktopWorkspaceCleanup.Reason(task) is { } desktopReason)
            {
                code = desktopReason;
                run.Held++;
            }
            else if (release?.State == WorktreeRetirementState.Complete)
            {
                outcome = WorktreeResidueCandidateOutcome.Removed;
                code = "removed";
                run.Removed++;
            }
            else
            {
            if (DesktopBoundaryAsync is not null) await DesktopBoundaryAsync("unsafe:residue-settled", task.Id, ct);
            var (authorized, reason) = _retirement is null
                ? (false, "release_required")
                : await _retirement.EvaluateEligibilityAsync(task, release, ct);
            code = reason ?? "release_required";
            if (authorized && execute && !preview && actions < run.ActionBudget && _retirement is not null && release is not null)
            {
                // CARD-1717 D-1: system:desktop-legacy-policy admission (the live switch and the retry cursor)
                // is inside TryRetireAsync, under the repository lease. This sweep does not apply that switch.
                WorktreeRemoval? removed = null;
                try
                {
                    removed = await _retirement.TryRetireAsync(release, run.Id, ct);
                }
                catch (WorkspaceAdmissionBusyException)
                {
                    outcome = WorktreeResidueCandidateOutcome.Deferred;
                    code = WorkspaceAdmissionBusyException.ProblemCode;
                    run.Deferred++;
                }
                actions++;
                if (removed is { IsClean: true })
                {
                    outcome = WorktreeResidueCandidateOutcome.Removed;
                    code = "removed";
                    run.Removed++;
                }
                else if (removed is not null && (removed.DirectoryGone || removed.Unregistered || removed.BranchDeleted))
                {
                    outcome = WorktreeResidueCandidateOutcome.Partial;
                    code = removed.Residue ?? "partial";
                    run.Partial++;
                }
                else if (removed is not null)
                {
                    outcome = WorktreeResidueCandidateOutcome.Refused;
                    code = removed.Residue ?? "refused";
                    run.Refused++;
                    StampTaskCooldown(cursors, taskCursorKey, now);
                }
            }
            else if (!authorized)
            {
                run.Held++;
            }
            }

            if (ShouldWriteRow(cursors, taskCursorKey, nameof(WorktreeResidueLane.SettledTask), outcome, code, preview, now))
            {
                rows++;
                _store.AddCandidate(new Domain.Entities.WorktreeResidueRunCandidate
                {
                    Id = Guid.NewGuid(),
                    RunId = run.Id,
                    Lane = nameof(WorktreeResidueLane.SettledTask),
                    Outcome = outcome.ToString(),
                    ReasonCode = code,
                    TaskId = task.Id,
                    RetirementId = release?.Id,
                    DirectoryRemoved = DesktopWorkspaceCleanup.Reason(task) is not null ? false : null,
                    RegistrationRemoved = DesktopWorkspaceCleanup.Reason(task) is not null ? false : null,
                    BranchRemoved = DesktopWorkspaceCleanup.Reason(task) is not null ? false : null,
                    Path = task.WorktreePath,
                    Branch = task.WorktreeBranch,
                    EvaluatedAt = now,
                });
            }
            run.Candidates++;
        }

        foreach (var op in landings)
        {
            ct.ThrowIfCancellationRequested();
            var outcome = WorktreeResidueCandidateOutcome.Held;
            var code = "publication_retry";
            Guid? requestId = null;
            var cursorKey = PublicationLanePolicy.CursorKey(op.Id);
            var cursor = cursors.GetValueOrDefault(cursorKey);
            var earlierRetries = queuedBefore.GetValueOrDefault(op.Id);
            var decision = PublicationLanePolicy.Decide(op, earlierRetries, cursor, now, _settings);
            var owner = tasks.SingleOrDefault(t => t.Id == op.TaskId);
            if (op.SourceDesktopWorkspaceKind != DesktopWorkspaceKind.Checkout || op.SourceTaskRefWorkspaceBindingId is not null
                || owner is not null && DesktopWorkspaceCleanup.Reason(owner) is not null)
            {
                code = op.SourceDesktopWorkspaceKind == DesktopWorkspaceKind.RefOnly
                    || owner?.DesktopWorkspaceKind == DesktopWorkspaceKind.RefOnly ? "desktop_not_required" : "desktop_workspace_kind_invalid";
                run.Held++;
            }
            else if (decision == PublicationLaneDecision.Cooldown)
            {
                // Paced: the retry queued within CleanupRetryCooldownDays has not had its daily run yet.
                code = "cooldown";
                run.Held++;
            }
            else if (execute && !preview && actions < run.ActionBudget && _lands is not null)
            {
                if (decision == PublicationLaneDecision.Abandon)
                {
                    try
                    {
                        await _lands.AbandonCleanupAsync(op.TaskId, op.Id, earlierRetries, ct);
                        actions++;
                        outcome = WorktreeResidueCandidateOutcome.Refused;
                        code = "cleanup_abandoned";
                        run.Refused++;
                        _logger.LogWarning("Worktree residue cleanup abandoned task={TaskId} operation={OperationId} retries={Retries} reason={Reason} path={Path}",
                            op.TaskId, op.Id, earlierRetries, op.LastReason, op.WorktreePath);
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        outcome = WorktreeResidueCandidateOutcome.Refused;
                        code = (ex as Antiphon.Server.Application.Exceptions.HttpException)?.Code ?? "cleanup_abandon_refused";
                        run.Refused++;
                    }
                }
                else
                {
                    try
                    {
                        var queued = await _lands.RequestCleanupRetryAsync(op.TaskId, op.Id, run.Id, ct);
                        actions++;
                        outcome = WorktreeResidueCandidateOutcome.Queued;
                        code = "retry_queued";
                        requestId = queued.RequestId;
                        run.Queued++;
                        StampLandingCooldown(cursors, cursorKey, now);
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        outcome = WorktreeResidueCandidateOutcome.Refused;
                        code = "publication_unconfirmed";
                        run.Refused++;
                    }
                }
            }
            else
            {
                run.Held++;
            }

            if (ShouldWriteRow(cursors, cursorKey, nameof(WorktreeResidueLane.Publication), outcome, code, preview, now))
            {
                rows++;
                _store.AddCandidate(new Domain.Entities.WorktreeResidueRunCandidate
                {
                    Id = Guid.NewGuid(),
                    RunId = run.Id,
                    Lane = nameof(WorktreeResidueLane.Publication),
                    Outcome = outcome.ToString(),
                    ReasonCode = code,
                    TaskId = op.TaskId,
                    LandingOperationId = op.Id,
                    LandRequestId = requestId,
                    DirectoryRemoved = code == "desktop_not_required" ? false : null,
                    RegistrationRemoved = code == "desktop_not_required" ? false : null,
                    BranchRemoved = code == "desktop_not_required" ? false : null,
                    Path = op.WorktreePath,
                    Branch = op.SourceFullRef,
                    EvaluatedAt = now,
                });
            }
            run.Candidates++;
        }

        var scanned = scan.Select(entry => (Entry: entry, Matched: entry.IsSetAside ? 0 : tasks.Count(t =>
            PathsEqual(t.WorktreePath, entry.Path) || BranchesEqual(t.WorktreeBranch, entry.Branch)))).ToList();
        // CARD-2829: only the creation record can tell whose an unmatched folder is. A project's preview sees that
        // project's tasks only, so there it means nothing.
        var creations = _creations is null || projectId is not null ? []
            : await SweepCreationsAsync(_creations,
                scanned.Where(s => !s.Entry.IsSetAside && s.Matched == 0 && s.Entry.Path.Length > 0).Select(s => s.Entry.Path),
                execute && !preview ? run.ActionBudget - actions : 0, now, ct);
        actions += creations.Values.Count(IsAction);

        foreach (var (entry, matched) in scanned)
        {
            var path = entry.Path;
            string? branch = entry.Branch;
            string reason;
            UnclaimedCreationResult? creation = null;
            if (entry.IsSetAside)
            {
                reason = SetAsidePresent;
                branch = null;
                if (path.Length > 1000)
                {
                    path = Path.GetFileName(path);
                    _logger.LogWarning("Set-aside path exceeds inventory limit, recording only {Leaf}", path);
                }
            }
            else
            {
                if (matched == 1) continue;
                reason = matched == 0 ? "identity_unknown" : "identity_ambiguous";
                if (creations.Remove(path, out creation)) reason = creation.Reason;
            }
            _store.AddCandidate(new Domain.Entities.WorktreeResidueRunCandidate
            {
                Id = Guid.NewGuid(),
                RunId = run.Id,
                Lane = nameof(WorktreeResidueLane.Inventory),
                Outcome = (creation?.Outcome ?? WorktreeResidueCandidateOutcome.Held).ToString(),
                ReasonCode = reason,
                TaskId = creation?.TaskId,
                DirectoryRemoved = creation?.Removal?.DirectoryGone,
                RegistrationRemoved = creation?.Removal?.Unregistered,
                BranchRemoved = creation?.Removal?.BranchDeleted,
                Path = path,
                Branch = branch,
                EvaluatedAt = now,
            });
            rows++;
            run.Candidates++;
            switch (creation?.Outcome)
            {
                case WorktreeResidueCandidateOutcome.Removed: run.Removed++; break;
                case WorktreeResidueCandidateOutcome.Partial: run.Partial++; break;
                case WorktreeResidueCandidateOutcome.Refused: run.Refused++; break;
                case WorktreeResidueCandidateOutcome.Deferred: run.Deferred++; break;
                default: run.Held++; break;
            }
        }

        run.ActionsAccepted = actions;
        _logger.LogInformation(
            "Worktree residue run {RunId} preview={Preview} candidates={Candidates} rows={Rows} unchanged={Unchanged}",
            run.Id, preview, run.Candidates, rows, run.Candidates - rows);
        run.FinishedAt = _clock.GetUtcNow().UtcDateTime;
        await _unitOfWork.SaveAsync(ct);
        var page = await _store.LoadRunPageAsync(run.Id, Math.Max(1, _settings.RunResultPageSize), ct);
        return new WorktreeResidueRunDto(
            run.Id, run.StartedAt, run.FinishedAt, run.Execute, run.Preview, run.ActionBudget, run.ActionsAccepted,
            run.Candidates, run.Held, run.Deferred, run.Queued, run.Refused, run.Partial, run.Removed,
            page.Select(c => new WorktreeResidueCandidateDto(
                c.Id, c.Lane, c.Outcome, c.ReasonCode, c.TaskId, c.RetirementId, c.LandingOperationId, c.LandRequestId,
                c.Path, c.Branch, c.DirectoryRemoved, c.RegistrationRemoved, c.BranchRemoved)).ToList(),
            0, _settings.RunResultPageSize, run.Candidates);
    }

    /// <summary>
    /// CARD-2829. What each path with a creation record is, after at most <paramref name="budget"/> removals. The wait of
    /// a refused one is over when the next daily run comes, so the ones not tried for the longest time go first: those
    /// that are refused every day would take all the actions otherwise.
    /// </summary>
    private async Task<Dictionary<string, UnclaimedCreationResult>> SweepCreationsAsync(
        UnclaimedWorktreeCreationCleanup creations, IEnumerable<string> paths, int budget, DateTime now, CancellationToken ct)
    {
        static string Key(UnclaimedCreationResult creation) => "creation:" + creation.CreationId.ToString("N");
        var found = new Dictionary<string, UnclaimedCreationResult>(PathComparer);
        foreach (var path in paths.Distinct(PathComparer))
            if (await creations.EvaluateAsync(path, ct) is { } creation) found[path] = creation;
        if (budget <= 0) return found;
        var removable = found.Where(pair => pair.Value.Reason == UnclaimedWorktreeCreationCleanup.Removable).ToList();
        var cursors = await LoadCursorsAsync(removable.Select(pair => Key(pair.Value)).ToList(), ct);
        foreach (var (path, creation) in removable
            .OrderBy(pair => cursors.GetValueOrDefault(Key(pair.Value))?.LastEvaluatedAt ?? DateTime.MinValue).ToList())
        {
            var key = Key(creation);
            if (cursors.GetValueOrDefault(key)?.NotBefore is DateTime notBefore && notBefore > now)
            {
                found[path] = creation with { Reason = "cooldown" };
                continue;
            }
            if (budget == 0) continue;
            var result = found[path] = await creations.RemoveAsync(path, creation, ct);
            if (IsAction(result)) budget--;
            if (result.Outcome is WorktreeResidueCandidateOutcome.Refused or WorktreeResidueCandidateOutcome.Partial)
            {
                StampTaskCooldown(cursors, key, now);
                cursors[key].LastOutcomeKey = OutcomeKey(nameof(WorktreeResidueLane.Inventory), result.Outcome, result.Reason);
            }
        }
        return found;
    }

    private static bool IsAction(UnclaimedCreationResult creation) =>
        creation.Outcome is not (WorktreeResidueCandidateOutcome.Held or WorktreeResidueCandidateOutcome.Deferred);

    /// <summary>
    /// CARD-1446 D-4 (S4c): a queued cleanup retry paces the next one by <c>CleanupRetryCooldownDays</c>
    /// (0 only touches <c>LastEvaluatedAt</c>). The cursor is saved with the run.
    /// </summary>
    private void StampLandingCooldown(Dictionary<string, Domain.Entities.WorktreeResidueCandidateCursor> cursors, string key, DateTime now)
    {
        var cursor = GetOrAddCursor(cursors, key, now);
        cursor.LastEvaluatedAt = now;
        cursor.NotBefore = _settings.CleanupRetryCooldownDays > 0 ? now.AddDays(_settings.CleanupRetryCooldownDays) : null;
    }

    /// <summary>A refused SettledTask retirement is not retried for 24 hours (CARD-0459 fairness cursor).</summary>
    private void StampTaskCooldown(Dictionary<string, Domain.Entities.WorktreeResidueCandidateCursor> cursors, string key, DateTime now)
    {
        var cursor = GetOrAddCursor(cursors, key, now);
        cursor.LastEvaluatedAt = now;
        cursor.NotBefore = now.AddHours(24);
    }

    /// <summary>
    /// CARD-1446 D-5 (S5). A non-preview run stamps the candidate's cursor with
    /// <c>&lt;Lane&gt;|&lt;Outcome&gt;|&lt;ReasonCode&gt;</c> and writes a <c>Held</c> row only when that key differs
    /// from the stored one (or no cursor existed yet); action rows (<c>Queued</c>, <c>Refused</c>, <c>Partial</c>,
    /// <c>Removed</c>) are always written. A preview run writes every row and leaves the cursor alone, so the next
    /// daily run still records a change the operator previewed. Run counters count every evaluation either way.
    /// </summary>
    private bool ShouldWriteRow(
        Dictionary<string, Domain.Entities.WorktreeResidueCandidateCursor> cursors,
        string cursorKey,
        string lane,
        WorktreeResidueCandidateOutcome outcome,
        string code,
        bool preview,
        DateTime now)
    {
        if (preview) return true;
        var cursor = GetOrAddCursor(cursors, cursorKey, now);
        var key = OutcomeKey(lane, outcome, code);
        var unchanged = outcome == WorktreeResidueCandidateOutcome.Held
            && string.Equals(cursor.LastOutcomeKey, key, StringComparison.Ordinal);
        cursor.LastOutcomeKey = key;
        cursor.LastEvaluatedAt = now;
        return !unchanged;
    }

    internal static string TaskCursorKey(Guid taskId) => "task:" + taskId.ToString("N");

    internal static string OutcomeKey(string lane, WorktreeResidueCandidateOutcome outcome, string code)
    {
        var key = lane + "|" + outcome + "|" + code;
        return key.Length <= 200 ? key : key[..200];
    }

    private async Task<Dictionary<string, Domain.Entities.WorktreeResidueCandidateCursor>> LoadCursorsAsync(
        List<string> keys, CancellationToken ct)
    {
        var cursors = new Dictionary<string, Domain.Entities.WorktreeResidueCandidateCursor>(StringComparer.Ordinal);
        if (keys.Count == 0) return cursors;
        foreach (var cursor in await _store.LoadCursorsAsync(keys, ct))
            cursors[cursor.CandidateKey] = cursor;
        return cursors;
    }

    private Domain.Entities.WorktreeResidueCandidateCursor GetOrAddCursor(
        Dictionary<string, Domain.Entities.WorktreeResidueCandidateCursor> cursors, string key, DateTime now)
    {
        if (cursors.TryGetValue(key, out var cursor)) return cursor;
        cursor = new Domain.Entities.WorktreeResidueCandidateCursor { Id = Guid.NewGuid(), CandidateKey = key, LastEvaluatedAt = now };
        _store.AddCursor(cursor);
        cursors[key] = cursor;
        return cursor;
    }

    /// <summary>
    /// CARD-0664 D-8: release orphaned workspace-use <c>Launch</c> rows before classifying, on
    /// daily and preview runs alike (<c>Execute</c> gates actions, not this hygiene write).
    /// Best-effort: a failed reconcile never fails the run.
    /// </summary>
    private async Task ReconcileReservationsAsync(CancellationToken ct)
    {
        if (_reservations is null) return;
        try
        {
            var released = await _reservations.ReleaseOrphanedConsumersAsync(ct);
            if (released > 0)
                _logger.LogInformation("Workspace reservations reconciled: released {Count} orphaned Launch rows", released);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Workspace reservation reconcile failed before the worktree-residue run");
        }
    }

    private WorktreeResidueResult ToLegacyResult(WorktreeResidueRunDto dto)
    {
        var rows = dto.Rows.Select(r => new WorktreeResidueRow(
            r.Path ?? "", r.Branch ?? "", null, "", r.TaskId, null,
            r.Outcome == nameof(WorktreeResidueCandidateOutcome.Removed) ? WorktreeResidueLabel.Eligible : WorktreeResidueLabel.Unknown,
            r.ReasonCode, r.ReasonCode, r.Outcome != nameof(WorktreeResidueCandidateOutcome.Removed))).ToList();
        return new WorktreeResidueResult(dto.StartedAt, TimeSpan.Zero, dto.Execute,
            new WorktreeResidueCounts(dto.Held, 0, 0, 0, 0, 0, dto.Held + dto.Refused + dto.Partial, dto.Removed),
            rows, rows.Where(r => r.Keep).ToList(), dto.Removed);
    }

    internal static IReadOnlyList<WorktreeResidueRow> Classify(
        IReadOnlyList<WorktreeResidueFacts> facts,
        WorktreeResidueSettings settings,
        DateTime utcNow)
    {
        var rows = new List<WorktreeResidueRow>(facts.Count);
        foreach (var fact in facts)
            rows.Add(ClassifyOne(fact, settings, utcNow));
        return rows;
    }

    internal static WorktreeResidueRow ClassifyOne(
        WorktreeResidueFacts facts,
        WorktreeResidueSettings settings,
        DateTime utcNow)
    {
        if (facts.Task is null)
            return Row(facts, WorktreeResidueLabel.Unknown, "Unknown", "no AgentTask row", keep: true);

        var task = facts.Task;
        if (task.DesktopWorkspaceKind != DesktopWorkspaceKind.Checkout || task.TaskRefWorkspaceBindingId is not null)
            return Row(facts, WorktreeResidueLabel.Unknown,
                task.DesktopWorkspaceKind == DesktopWorkspaceKind.RefOnly ? "RefOnly" : "WorkspaceHeld",
                "desktop_not_required; binding=" + task.TaskRefWorkspaceBindingId, keep: true);
        if (LiveStatuses.Contains(task.Status))
            return Row(facts, WorktreeResidueLabel.Live, "Live", $"task is {task.Status}", keep: true);

        var completed = task.CompletedAt;
        if (completed is null
            || utcNow - completed.Value < TimeSpan.FromMinutes(settings.MinSettledMinutes))
        {
            var age = completed is null
                ? "completion time unknown"
                : $"settled {(int)(utcNow - completed.Value).TotalMinutes} minutes ago";
            return Row(
                facts,
                WorktreeResidueLabel.Settling,
                "Settling",
                $"{age} (min {settings.MinSettledMinutes})",
                keep: true);
        }

        if (facts.BranchExists && !facts.IsAncestor)
        {
            return Row(
                facts,
                WorktreeResidueLabel.Unmerged,
                $"Unmerged ({facts.AheadCount} ahead)",
                $"{facts.AheadCount} commit(s) not on {facts.TargetRef}",
                keep: true);
        }

        var includeUntracked = IncludeUntracked(task);
        if (facts.DirectoryExists
            && (facts.HasTrackedModifications || (includeUntracked && facts.HasUntrackedModifications)))
        {
            var why = includeUntracked
                ? "directory has tracked or untracked modifications"
                : "directory has tracked modifications";
            return Row(facts, WorktreeResidueLabel.Dirty, "Dirty", why, keep: true);
        }

        return Row(facts, WorktreeResidueLabel.Unknown, "Evidence required", "Explicit landing cleanup receipt required; legacy events and TTL grant no authority", keep: true);
    }

    private async Task<WorktreeResidueRow> TryRemoveEligibleAsync(
        WorktreeResidueRow row, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(row.RepoPath) || string.IsNullOrWhiteSpace(row.Path))
        {
            _logger.LogWarning(
                "Worktree residue eligible row skipped: missing repo or path branch={Branch} task={TaskId}",
                row.Branch,
                row.TaskId);
            return row with
            {
                Keep = true,
                Detail = "eligible but missing repo or path",
                Residue = "missing repo or path"
            };
        }

        try
        {
            var mergedInto = string.IsNullOrWhiteSpace(row.TargetRef) ? null : row.TargetRef;
            var removal = await _worktrees.TryRemoveAsync(
                row.RepoPath, row.Path, mergedInto, cancellationToken);
            if (removal.IsClean)
            {
                _logger.LogInformation(
                    "Worktree residue removed path={Path} branch={Branch} task={TaskId}",
                    row.Path,
                    row.Branch,
                    row.TaskId);
                return row;
            }

            _logger.LogWarning(
                "Worktree residue remove left residue path={Path} branch={Branch} task={TaskId} residue={Residue}",
                row.Path,
                row.Branch,
                row.TaskId,
                removal.Residue);
            return row with
            {
                Keep = true,
                Detail = removal.Residue ?? "cleanup incomplete",
                Residue = removal.Residue
            };
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(
                ex,
                "Worktree residue remove failed path={Path} branch={Branch} task={TaskId}",
                row.Path,
                row.Branch,
                row.TaskId);
            return row with
            {
                Keep = true,
                Detail = ex.Message,
                Residue = ex.Message
            };
        }
    }

    private async Task<IReadOnlyList<WorktreeResidueTaskSnapshot>> LoadTasksAsync(
        CancellationToken cancellationToken) =>
        await _store.LoadTaskSnapshotsAsync(cancellationToken);

    private static WorktreeResidueTaskSnapshot? MatchTask(
        WorktreeResidueScanEntry entry,
        IReadOnlyList<WorktreeResidueTaskSnapshot> tasks)
    {
        var pathHits = tasks.Where(t => PathsEqual(t.WorktreePath, entry.Path)).ToList();
        var branchHits = tasks.Where(t => BranchesEqual(t.WorktreeBranch, entry.Branch)).ToList();
        var matches = pathHits
            .Concat(branchHits)
            .DistinctBy(t => t.Id)
            .ToList();
        if (matches.Count == 0)
            return null;
        var live = matches.FirstOrDefault(t => LiveStatuses.Contains(t.Status));
        if (live is not null)
            return live;
        if (pathHits.Count == 1)
            return pathHits[0];
        return matches
            .OrderByDescending(t => t.CompletedAt ?? DateTime.MinValue)
            .First();
    }

    private static bool IncludeUntracked(WorktreeResidueTaskSnapshot task) => true;

    private static WorktreeResidueRow Row(
        WorktreeResidueFacts facts,
        WorktreeResidueLabel label,
        string display,
        string detail,
        bool keep) =>
        new(
            facts.Path,
            facts.Branch,
            facts.RepoPath,
            facts.TargetRef,
            facts.Task?.Id,
            facts.Task?.Status,
            label,
            display,
            detail,
            keep);

    private static WorktreeResidueCounts Count(IReadOnlyList<WorktreeResidueRow> rows, int removed) =>
        new(
            Unknown: rows.Count(r => r.Label == WorktreeResidueLabel.Unknown),
            Live: rows.Count(r => r.Label == WorktreeResidueLabel.Live),
            Settling: rows.Count(r => r.Label == WorktreeResidueLabel.Settling),
            Unmerged: rows.Count(r => r.Label == WorktreeResidueLabel.Unmerged),
            Dirty: rows.Count(r => r.Label == WorktreeResidueLabel.Dirty),
            Eligible: rows.Count(r => r.Label == WorktreeResidueLabel.Eligible),
            Kept: rows.Count(r => r.Keep),
            Removed: removed);

    private static bool PathsEqual(string? left, string? right)
    {
        if (string.IsNullOrWhiteSpace(left) || string.IsNullOrWhiteSpace(right))
            return false;
        try
        {
            var a = Path.GetFullPath(left).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            var b = Path.GetFullPath(right).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            return a.Equals(b, PathComparison);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return string.Equals(left, right, PathComparison);
        }
    }

    private static bool BranchesEqual(string? left, string? right) =>
        !string.IsNullOrWhiteSpace(left)
        && !string.IsNullOrWhiteSpace(right)
        && string.Equals(left.Trim(), right.Trim(), StringComparison.OrdinalIgnoreCase);

    private static string? FirstNonEmpty(string? a, string? b) =>
        !string.IsNullOrWhiteSpace(a) ? a : !string.IsNullOrWhiteSpace(b) ? b : null;

    private static StringComparison PathComparison =>
        OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    private static StringComparer PathComparer =>
        OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
}
