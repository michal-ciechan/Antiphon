using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Exceptions;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Domain.Entities;
using Microsoft.Extensions.Options;

namespace Antiphon.Server.Application.Services;

/// <summary>
/// CARD-0328 S3: classify leftover delegate (legacy or card/stage) worktrees, directories, and branches
/// against <c>AgentTasks</c>. Removes <see cref="WorktreeResidueLabel.Eligible"/> rows only when
/// <c>WorktreeResidue:Execute</c> is true.
/// </summary>
public sealed class WorktreeResidueSweepService
{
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
    private readonly CardWorktreeCleanupScheduler? _cards;
    private readonly IWorkspaceReservationJournal? _reservations;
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
        CardWorktreeCleanupScheduler? cards = null)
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
        _cards = cards;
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
        var all = await _store.LoadWorktreeTasksAsync(ct);
        var scoped = projectId.HasValue || boardId.HasValue;
        var cardIds = all.Where(t => t.CardId.HasValue).Select(t => t.CardId!.Value).Distinct().ToArray();
        var cards = await _store.LoadCardsAsync(cardIds, ct);
        bool InScope(AgentTask task)
        {
            if (task.CardId is not Guid id) return boardId is null && (projectId is null || task.ProjectId == projectId);
            return cards.TryGetValue(id, out var card)
                && (task.ProjectId is null || task.ProjectId == card.ProjectId)
                && (projectId is null || projectId == card.ProjectId)
                && (boardId is null || boardId == card.BoardId);
        }
        var tasks = all.Where(InScope).ToDictionary(t => t.Id);
        var scan = scoped ? Array.Empty<WorktreeResidueScanEntry>()
            : await _worktrees.ScanResidueCandidatesAsync(all.Select(t => t.RepoPath)
                .Where(p => !string.IsNullOrWhiteSpace(p)).Select(p => p!).Distinct(PathComparer).ToList(), ct);
        var allIds = all.Select(t => t.Id).ToHashSet();
        var landings = (await _store.LoadCleanupLandingsAsync(ct))
            .Where(op => tasks.ContainsKey(op.TaskId) || !scoped && !allIds.Contains(op.TaskId)).ToList();
        var landingIds = landings.Select(o => o.Id).ToList();
        var queuedBefore = landingIds.Count == 0 ? new Dictionary<Guid, int>()
            : await _store.CountScheduledRetriesAsync(landingIds, ct);
        var releases = (await _store.LoadActiveRetirementsAsync(ct)).ToDictionary(r => (r.TaskId, r.TaskAttempt));

        // Discovery can lose an insert race and clear the unit of work. Run it before
        // tracking the header or any cursor. A completed header never closes discovery.
        if (_cards is not null)
        {
            var selectedCards = tasks.Values.Where(t => t.CardId.HasValue).Select(t => cards[t.CardId!.Value]).Distinct();
            await _cards.DiscoverAsync(selectedCards, ct);
        }
        _store.AddRun(run);
        await _unitOfWork.SaveAsync(ct);

        var taskIds = tasks.Keys.ToArray();
        var endpoints = await _store.LoadEndpointsAsync(taskIds, ct);
        var interrupted = run.Execute && _cards is not null && endpoints.Count > 0
            ? await _store.LoadInterruptedVisitsAsync(taskIds, ct) : [];
        var priorVisits = interrupted.ToLookup(r => (r.TaskId, r.TaskAttempt, r.DoneRevisionId, r.EndpointIdentity));
        var byOperation = landings.ToDictionary(o => o.Id);
        var linkedReleases = new HashSet<Guid>();
        var linkedLandings = new HashSet<Guid>();
        var localTasks = new HashSet<Guid>();
        var candidates = new List<(string Key, WorktreeResidueRunCandidate Row)>();
        foreach (var endpoint in endpoints)
        {
            var target = endpoint.Target;
            var task = tasks[target.TaskId];
            if (target.RetirementId is Guid releaseId) linkedReleases.Add(releaseId);
            if (target.LandingOperationId is Guid opId) linkedLandings.Add(opId);
            if (_cards is null) continue;
            var current = task.CardId == target.Cleanup.CardId && task.Attempt == target.TaskAttempt
                && cards[target.Cleanup.CardId] is { Status: CardStatus.Done } currentCard
                && currentCard.DoneRevisionId == target.Cleanup.DoneRevisionId;
            if (!current && (endpoint.OperationId is null || endpoint.State == CardWorktreeCleanupEndpointState.Complete))
                continue;

            var row = EndpointRow(endpoint, run.Id, now);
            var pending = priorVisits[(row.TaskId, row.TaskAttempt, row.DoneRevisionId, row.EndpointIdentity)];
            if (pending.Any(old => old.EndpointId != row.EndpointId || old.TargetId != row.TargetId
                || old.Path != row.Path || old.Branch != row.Branch || old.RunnerStoreId != row.RunnerStoreId))
                row.ReasonCode = "admission_identity_changed";
            if (endpoint.EndpointIdentity == "local" && current && SameWorkspace(task, endpoint.RepositoryPath,
                    endpoint.WorktreePath, endpoint.SourceFullRef))
            {
                // A legacy claim owns its command through finalization. Never replace
                // its attempt or ask the CardDone executor to cross its fence.
                var release = releases.GetValueOrDefault((task.Id, task.Attempt));
                if (release is not null && release.CallerIdentity != "card-done"
                    && (release.ClaimAttemptId.HasValue || release.CommandIntentId.HasValue)
                    && SameWorkspace(task, release.RepositoryPath, release.WorktreePath, release.SourceFullRef))
                    continue;
                localTasks.Add(task.Id);
                if (task.ActiveLandingId is Guid landingId && byOperation.TryGetValue(landingId, out var landing)
                    && landing.TaskId == task.Id && SameWorkspace(task, landing.RepositoryPath, landing.WorktreePath, landing.SourceFullRef))
                {
                    linkedLandings.Add(landingId);
                    row.LandingOperationId ??= landingId;
                }
            }
            candidates.Add(($"endpoint:{endpoint.Id:N}", row));
        }

        foreach (var task in tasks.Values)
        {
            if (localTasks.Contains(task.Id)) continue;
            var release = releases.GetValueOrDefault((task.Id, task.Attempt));
            if (release is not null && (linkedReleases.Contains(release.Id) || release.CallerIdentity == "card-done")) continue;
            var missing = _cards is not null && task.CardId is Guid cid
                && cards[cid] is { Status: CardStatus.Done, DoneRevisionId: null };
            candidates.Add((TaskCursorKey(task.Id), new()
            {
                Id = Guid.NewGuid(), RunId = run.Id, Lane = nameof(WorktreeResidueLane.SettledTask),
                TaskId = task.Id, TaskAttempt = task.Attempt, CardId = task.CardId, RetirementId = release?.Id,
                Path = task.WorktreePath, Branch = task.WorktreeBranch, EvaluatedAt = now,
                ReasonCode = missing ? "done_revision_missing" : ""
            }));
        }
        foreach (var op in landings)
        {
            if (linkedLandings.Contains(op.Id)) continue;
            candidates.Add((PublicationLanePolicy.CursorKey(op.Id), new()
            {
                Id = Guid.NewGuid(), RunId = run.Id, Lane = nameof(WorktreeResidueLane.Publication),
                TaskId = op.TaskId, LandingOperationId = op.Id, Path = op.WorktreePath, Branch = op.SourceFullRef, EvaluatedAt = now
            }));
        }

        var keys = candidates.Select(c => c.Key).Concat(landingIds.Select(PublicationLanePolicy.CursorKey))
            .Concat(localTasks.Select(TaskCursorKey)).Distinct().ToList();
        if (!preview && keys.Count != 0) await _store.EnsureCursorsAsync(keys.ToArray(), ct);
        var cursors = await LoadCursorsAsync(keys, ct);
        var admission = new WorktreeResidueAdmission(_store, _unitOfWork, _clock);
        var rows = 0;
        foreach (var (key, row) in candidates.OrderBy(c => cursors.GetValueOrDefault(c.Key)?.LastEvaluatedAt)
                     .ThenBy(c => c.Key, StringComparer.Ordinal))
        {
            ct.ThrowIfCancellationRequested();
            var task = tasks.GetValueOrDefault(row.TaskId!.Value);
            var cursor = cursors.GetValueOrDefault(key);
            Task<string?> Accept(CancellationToken token) => admission.AcceptAsync(row, key, token);
            var outcome = WorktreeResidueCandidateOutcome.Held;
            var code = row.ReasonCode;
            var op = row.LandingOperationId is Guid id ? byOperation.GetValueOrDefault(id) : null;
            var retries = op is null ? 0 : queuedBefore.GetValueOrDefault(op.Id);
            var decision = op is null ? PublicationLaneDecision.Queue : PublicationLanePolicy.Decide(op, retries,
                cursors.GetValueOrDefault(PublicationLanePolicy.CursorKey(op.Id)), now, _settings);
            if (code == "admission_identity_changed") outcome = WorktreeResidueCandidateOutcome.Held;
            else if (row.EndpointId.HasValue && decision != PublicationLaneDecision.Abandon)
            {
                if (row.EndpointState == CardWorktreeCleanupEndpointState.Complete)
                    (outcome, code) = (WorktreeResidueCandidateOutcome.Removed, "removed");
                else if (row.EndpointState == CardWorktreeCleanupEndpointState.NotRequired) code = "desktop_not_required";
                else if (row.NextAttemptAt > now || cursor?.NotBefore > now || decision == PublicationLaneDecision.Cooldown
                    || row.Lane == nameof(WorktreeResidueLane.CardDoneLocal)
                        && cursors.GetValueOrDefault(TaskCursorKey(task!.Id))?.NotBefore > now) code = "cooldown";
                else if (!run.Execute) code = preview ? "preview" : "execute_disabled";
                else
                {
                    (outcome, code) = await _cards!.VisitAsync(row, Accept, ct);
                    if (row.AcceptedAt is not null)
                    {
                        var updated = await _store.ReadEndpointAsync(row.EndpointId.Value, ct);
                        CopyEndpoint(row, updated);
                        // A fast recipient can already be partial. The issuing visit still queued the request.
                        if (updated.State == CardWorktreeCleanupEndpointState.Partial
                            && outcome == WorktreeResidueCandidateOutcome.Refused) outcome = WorktreeResidueCandidateOutcome.Partial;
                    }
                    if (code is "land_request_terminal" or "land_request_pending") row.LandRequestId = row.OperationId;
                }
            }
            else if (op is not null)
            {
                if (op.SourceDesktopWorkspaceKind != DesktopWorkspaceKind.Checkout || op.SourceTaskRefWorkspaceBindingId is not null
                    || task is not null && DesktopWorkspaceCleanup.Reason(task) is not null)
                {
                    code = op.SourceDesktopWorkspaceKind == DesktopWorkspaceKind.RefOnly
                        || task?.DesktopWorkspaceKind == DesktopWorkspaceKind.RefOnly ? "desktop_not_required" : "desktop_workspace_kind_invalid";
                    row.DirectoryRemoved = row.RegistrationRemoved = row.BranchRemoved = false;
                }
                else if (decision == PublicationLaneDecision.Cooldown) code = "cooldown";
                else if (!run.Execute || _lands is null) code = "publication_retry";
                else if (task is null || task.ActiveLandingId != op.Id || !new AgentTaskLandingState().HasPublication(op))
                    code = "publication_unconfirmed";
                else if (task.CurrentLandRequestId is not null && task.LandRequestedAt is not null) code = "land_request_pending";
                else if (decision == PublicationLaneDecision.Queue && await Accept(ct) is { } blocked)
                    (outcome, code) = (WorktreeResidueCandidateOutcome.Deferred, blocked);
                else
                {
                    try
                    {
                        if (decision == PublicationLaneDecision.Abandon)
                        {
                            await _lands.AbandonCleanupAsync(op.TaskId, op.Id, retries, ct);
                            (outcome, code) = (WorktreeResidueCandidateOutcome.Refused, "cleanup_abandoned");
                            _logger.LogWarning("Worktree residue cleanup abandoned task={TaskId} operation={OperationId} retries={Retries} reason={Reason} path={Path}",
                                op.TaskId, op.Id, retries, op.LastReason, op.WorktreePath);
                        }
                        else
                        {
                            var queued = await _lands.RequestCleanupRetryAsync(op.TaskId, op.Id, run.Id, ct);
                            row.LandRequestId = queued.RequestId;
                            (outcome, code) = (WorktreeResidueCandidateOutcome.Queued, "retry_queued");
                        }
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException && row.LandRequestId is null)
                    {
                        outcome = WorktreeResidueCandidateOutcome.Refused;
                        code = decision == PublicationLaneDecision.Abandon
                            ? (ex as HttpException)?.Code ?? "cleanup_abandon_refused" : "publication_unconfirmed";
                    }
                }
            }
            else
            {
                var owner = task!;
                var release = releases.GetValueOrDefault((owner.Id, owner.Attempt));
                if (DesktopBoundaryAsync is not null) await DesktopBoundaryAsync("before:residue-settled", owner.Id, ct);
                if (DesktopWorkspaceCleanup.Reason(owner) is { } desktop)
                {
                    row.DirectoryRemoved = row.RegistrationRemoved = row.BranchRemoved = false;
                    code = desktop;
                }
                else if (release?.State == WorktreeRetirementState.Complete)
                    (outcome, code) = (WorktreeResidueCandidateOutcome.Removed, "removed");
                else if (cursor?.NotBefore > now) code = "cooldown";
                else if (code.Length == 0)
                {
                    if (DesktopBoundaryAsync is not null) await DesktopBoundaryAsync("unsafe:residue-settled", owner.Id, ct);
                    var (authorized, reason) = _retirement is null ? (false, "release_required")
                        : await _retirement.EvaluateEligibilityAsync(owner, release, ct);
                    code = reason ?? "release_required";
                    if (authorized && run.Execute && release is not null)
                    {
                        if (await Accept(ct) is { } blocked) (outcome, code) = (WorktreeResidueCandidateOutcome.Deferred, blocked);
                        else
                        {
                            try
                            {
                                var result = await _retirement!.TryRetireAsync(release, run.Id, ct);
                                if (result.IsClean) (outcome, code) = (WorktreeResidueCandidateOutcome.Removed, "removed");
                                else if (result.DirectoryGone || result.Unregistered || result.BranchDeleted)
                                    (outcome, code) = (WorktreeResidueCandidateOutcome.Partial, result.Residue ?? "partial");
                                else
                                {
                                    (outcome, code) = (WorktreeResidueCandidateOutcome.Refused, result.Residue ?? "refused");
                                    StampTaskCooldown(cursors, key, now);
                                }
                            }
                            catch (WorkspaceAdmissionBusyException)
                            {
                                (outcome, code) = (WorktreeResidueCandidateOutcome.Deferred, WorkspaceAdmissionBusyException.ProblemCode);
                            }
                        }
                    }
                }
            }

            // Only join a previously spent debit to the exact endpoint's command.
            // Never move the debit to this run or change its accepted identity.
            if (row.EndpointId.HasValue && row.OperationId.HasValue)
                foreach (var prior in priorVisits[(row.TaskId, row.TaskAttempt, row.DoneRevisionId, row.EndpointIdentity)])
                {
                    if (prior.EndpointId != row.EndpointId || code == "admission_identity_changed") continue;
                    prior.OperationId = row.OperationId;
                    prior.RequestDigest = row.RequestDigest;
                    prior.RetirementId = row.RetirementId;
                    prior.LandingOperationId = row.LandingOperationId;
                }

            switch (outcome)
            {
                case WorktreeResidueCandidateOutcome.Held: run.Held++; break;
                case WorktreeResidueCandidateOutcome.Deferred: run.Deferred++; break;
                case WorktreeResidueCandidateOutcome.Queued: run.Queued++; break;
                case WorktreeResidueCandidateOutcome.Refused: run.Refused++; break;
                case WorktreeResidueCandidateOutcome.Removed: run.Removed++; break;
                case WorktreeResidueCandidateOutcome.Partial: run.Partial++; break;
            }
            row.Outcome = outcome.ToString();
            row.ReasonCode = code;
            // A budget loser keeps its old place ahead of the visits we just spent.
            if (code == "budget_exhausted" || ShouldWriteRow(cursors, key, row.Lane, outcome, code, preview, now))
            {
                if (row.AcceptedAt is null) _store.AddCandidate(row);
                rows++;
            }
            run.Candidates++;
        }

        foreach (var entry in scan)
        {
            var matched = all.Count(t => PathsEqual(t.WorktreePath, entry.Path)
                || BranchesEqual(t.WorktreeBranch, entry.Branch));
            if (matched == 1) continue;
            _store.AddCandidate(new Domain.Entities.WorktreeResidueRunCandidate
            {
                Id = Guid.NewGuid(),
                RunId = run.Id,
                Lane = nameof(WorktreeResidueLane.Inventory),
                Outcome = WorktreeResidueCandidateOutcome.Held.ToString(),
                ReasonCode = matched == 0 ? "identity_unknown" : "identity_ambiguous",
                Path = entry.Path,
                Branch = entry.Branch,
                EvaluatedAt = now,
            });
            rows++;
            run.Candidates++;
            run.Held++;
        }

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

    internal static WorktreeResidueRunCandidate EndpointRow(CardWorktreeCleanupEndpoint endpoint, Guid runId, DateTime now)
    {
        var target = endpoint.Target;
        var row = new WorktreeResidueRunCandidate
        {
            Id = Guid.NewGuid(), RunId = runId, EvaluatedAt = now, TaskId = target.TaskId, TaskAttempt = target.TaskAttempt,
            CardId = target.Cleanup.CardId, DoneRevisionId = target.Cleanup.DoneRevisionId, TargetId = target.Id,
            EndpointId = endpoint.Id, EndpointIdentity = endpoint.EndpointIdentity, RunnerId = endpoint.RunnerId,
            RunnerStoreId = endpoint.RunnerStoreId, Path = endpoint.WorktreePath, Branch = endpoint.SourceFullRef,
            Lane = endpoint.EndpointIdentity == "local" ? nameof(WorktreeResidueLane.CardDoneLocal) : nameof(WorktreeResidueLane.CardDoneMirror)
        };
        CopyEndpoint(row, endpoint);
        return row;
    }

    private static void CopyEndpoint(WorktreeResidueRunCandidate row, CardWorktreeCleanupEndpoint endpoint)
    {
        if (endpoint.EndpointIdentity == "local")
        {
            row.RetirementId = endpoint.Target.RetirementId;
            row.LandingOperationId = endpoint.Target.LandingOperationId;
        }
        row.OperationId = endpoint.OperationId;
        row.RequestDigest = endpoint.RequestDigest;
        row.EndpointState = endpoint.State;
        row.Retryable = endpoint.Retryable;
        row.NextAttemptAt = endpoint.NextAttemptAt;
        row.DirectoryRemoved = endpoint.DirectoryRemoved;
        row.RegistrationRemoved = endpoint.RegistrationRemoved;
        row.BranchRemoved = endpoint.BranchRemoved;
    }

    private static bool SameWorkspace(AgentTask task, string repo, string path, string branch) =>
        WorkspaceReservationKey.PathsEqual(task.WorktreePath ?? "", path)
        && WorkspaceReservationKey.PathsEqual(task.RepoPath ?? "", repo)
        && WorkspaceReservationKey.NormalizeRef(task.WorktreeBranch) == branch;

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
