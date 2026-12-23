using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Exceptions;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Domain.StateMachine;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Antiphon.Server.Application.Services;

public sealed class OrchestratorService
{
    private const int TrackerReadBudgetSeconds = 30;

    private readonly IOrchestratorStore _store;
    private readonly IUnitOfWork _unitOfWork;
    private readonly AgentRegistry _agentRegistry;
    private readonly AgentTuiLaunchResolver? _launchResolver;
    private readonly AgentSessionLaunchComposer _launchComposer;
    private readonly AgentSessionService _sessionService;
    private readonly AgentSessionLaunchQueue _launchQueue;
    private readonly RetryScheduler _retryScheduler;
    private readonly ExternalTrackerSyncService _externalTrackerSyncService;
    private readonly OrchestratorControlState _controlState;
    private readonly IEventBus _eventBus;
    private readonly OrchestratorSettings _settings;
    private readonly TimeProvider _timeProvider;
    private readonly ILogger<OrchestratorService> _logger;
    private readonly AgentSessionRuntime? _runtime;
    // CARD-0106 S2. Optional like the launch resolver beside it: absent, placeholders go
    // unresolved and the launch tripwire refuses them by name. Production always registers it.
    private readonly ApiKeyEnvResolver? _apiKeyEnvResolver;
    private readonly DelegationSettings _delegationSettings;

    public OrchestratorService(
        IOrchestratorStore store,
        IUnitOfWork unitOfWork,
        AgentRegistry agentRegistry,
        AgentSessionLaunchComposer launchComposer,
        AgentSessionService sessionService,
        AgentSessionLaunchQueue launchQueue,
        RetryScheduler retryScheduler,
        ExternalTrackerSyncService externalTrackerSyncService,
        OrchestratorControlState controlState,
        IEventBus eventBus,
        IOptions<OrchestratorSettings> settings,
        IOptions<DelegationSettings> delegationSettings,
        TimeProvider timeProvider,
        ILogger<OrchestratorService> logger,
        AgentSessionRuntime? runtime = null,
        AgentTuiLaunchResolver? launchResolver = null,
        ApiKeyEnvResolver? apiKeyEnvResolver = null)
    {
        _store = store;
        _unitOfWork = unitOfWork;
        _agentRegistry = agentRegistry;
        _launchResolver = launchResolver;
        _launchComposer = launchComposer;
        _sessionService = sessionService;
        _launchQueue = launchQueue;
        _retryScheduler = retryScheduler;
        _externalTrackerSyncService = externalTrackerSyncService;
        _controlState = controlState;
        _eventBus = eventBus;
        _settings = settings.Value;
        _delegationSettings = delegationSettings.Value;
        _timeProvider = timeProvider;
        _logger = logger;
        _runtime = runtime;
        _apiKeyEnvResolver = apiKeyEnvResolver;
    }

    public async Task<OrchestratorTickResult> PollTickAsync(CancellationToken ct)
    {
        var now = UtcNow();
        var reconciled = await ReconcileAsync(now, ct);
        if (_controlState.IsPaused || !_settings.Enabled)
        {
            var pausedResult = new OrchestratorTickResult(true, 0, 0, reconciled, 0, 0, 0, 0);
            await _eventBus.PublishToAllAsync("OrchestratorTick", pausedResult, ct);
            return pausedResult;
        }

        if (_controlState.TryStartPickup(now, _settings.GitHubReviewPickup.PollIntervalMinutes))
            await _externalTrackerSyncService.PickUpReviewsAsync(_settings.GitHubReviewPickup, ct);

        var pendingBoards = _controlState.DeferredTrackerBoards;
        if (pendingBoards is not null || ShouldRunTrackerSync(now))
        {
            // One deadline for all remote reads. The tick still owns local changes and dispatch.
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(TrackerReadBudgetSeconds), _timeProvider);
            using var reads = CancellationTokenSource.CreateLinkedTokenSource(ct, deadline.Token);
            var (_, deferred) = await _externalTrackerSyncService.SyncAsync(now, null, pendingBoards, reads.Token, ct);
            _controlState.MarkTrackerSynced(now, deferred);
        }

        var candidates = await LoadEligibleCandidatesAsync(now, ct);
        var activeByBoard = await _store.CountActiveSessionsByBoardAsync(ActiveSessionStatuses(), ct);
        var activeByColumn = await _store.CountActiveSessionsByColumnAsync(ActiveSessionStatuses(), ct);

        var dispatched = 0;
        var skippedGlobal = 0;
        var skippedColumn = 0;
        var claimedElsewhere = 0;
        var failures = 0;

        foreach (var candidate in candidates)
        {
            if (dispatched >= _settings.MaxDispatchesPerTick)
                break;

            var boardActive = activeByBoard.GetValueOrDefault(candidate.BoardId);
            if (boardActive >= Math.Max(1, candidate.BoardMaxConcurrentSessions))
            {
                skippedGlobal++;
                continue;
            }

            if (candidate.ColumnMaxConcurrentSessions is int columnMax
                && activeByColumn.GetValueOrDefault(candidate.BoardColumnId) >= Math.Max(0, columnMax))
            {
                skippedColumn++;
                continue;
            }

            var request = await PrepareStartRequestAsync(candidate, now, ct);
            if (request is null)
            {
                failures++;
                continue;
            }

            AgentLaunchSpec spec;
            Guid? tuiProfileRevisionId = null;
            string? effectiveModelId = null;
            string? delegationTokenHash = null;
            string? composedStamp = null;
            try
            {
                var resolved = await ResolveDispatchLaunchAsync(candidate, request, ct);
                spec = resolved.Launch.Spec;
                tuiProfileRevisionId = resolved.Launch.ProfileRevisionId;
                effectiveModelId = resolved.Launch.EffectiveModelId;
                delegationTokenHash = resolved.DelegationTokenHash;
                composedStamp = resolved.ComposedStamp;
                request = request with
                {
                    DefinitionName = spec.DefinitionName,
                    AgentKind = spec.Kind
                };
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogWarning(ex, "Failed to resolve agent launch for card {CardId}", candidate.CardId);
                await ScheduleFailureAsync(candidate.CardId, ex.Message, now, ct);
                await _unitOfWork.SaveAsync(ct);
                failures++;
                continue;
            }
            var claimedSessionId = await TryClaimCardAsync(
                candidate.CardId,
                candidate.ConcurrencyToken,
                request.DefinitionName,
                spec.Kind,
                request.Cols,
                request.Rows,
                now,
                ct,
                tuiProfileRevisionId,
                effectiveModelId,
                delegationTokenHash,
                composedStamp);
            if (claimedSessionId is null)
            {
                claimedElsewhere++;
                continue;
            }

            _launchQueue.Enqueue(request with { AgentKind = spec.Kind, PreclaimedSessionId = claimedSessionId }, spec);
            dispatched++;
            activeByBoard[candidate.BoardId] = boardActive + 1;
            activeByColumn[candidate.BoardColumnId] = activeByColumn.GetValueOrDefault(candidate.BoardColumnId) + 1;
        }

        var result = new OrchestratorTickResult(
            Paused: false,
            EligibleCards: candidates.Count,
            Dispatched: dispatched,
            Reconciled: reconciled,
            SkippedGlobalConcurrency: skippedGlobal,
            SkippedColumnConcurrency: skippedColumn,
            ClaimedElsewhere: claimedElsewhere,
            Failures: failures);

        await _eventBus.PublishToAllAsync("OrchestratorTick", result, ct);
        return result;
    }

    public async Task<OrchestratorStateDto> GetStateAsync(CancellationToken ct)
    {
        var activeStatuses = ActiveSessionStatuses();
        var now = UtcNow();

        var openTasks = await _store.ReadOpenTasksAsync(ct);

        var sessionIds = openTasks.Select(t => t.AgentSessionId).Distinct().ToList();
        var tasksBySession = openTasks
            .GroupBy(t => t.AgentSessionId)
            .ToDictionary(g => g.Key, g => g.First());

        var cardIds = openTasks
            .Where(t => t.CardId != null)
            .Select(t => t.CardId!.Value)
            .Distinct()
            .ToList();
        var taskCards = cardIds.Count == 0
            ? new Dictionary<Guid, RunningTaskCard>()
            : await _store.ReadTaskCardsAsync(cardIds, ct);

        var parentByTaskId = new Dictionary<Guid, Guid?>();
        var rootIds = openTasks.Select(t => t.RootTaskId).Distinct().ToList();
        if (rootIds.Count > 0)
        {
            var links = await _store.ReadTaskLinksAsync(rootIds, ct);
            foreach (var link in links)
                parentByTaskId[link.Id] = link.ParentTaskId;
        }

        // Include card-spawn sessions and sessions that own open non-Check tasks.
        var activeSessions = await _store.ReadActiveSessionsAsync(sessionIds, activeStatuses, ct);

        var retryQueue = await _store.ReadRetryQueueAsync(now, ct);

        var retryTaskRows = await _store.ReadRetryTasksAsync(ct);

        var usage = await _store.GetCombinedUsageAsync(ct);

        var candidates = new List<RunningFamilyRow>();
        foreach (var session in activeSessions)
        {
            tasksBySession.TryGetValue(session.Id, out var openTask);
            var source = session.CardId != null
                ? OrchestratorSessionSource.Card
                : OrchestratorSessionSource.Delegation;
            if (source == OrchestratorSessionSource.Delegation && openTask is null)
                continue;

            Guid? cardId;
            string? cardIdentifier;
            string? cardTitle;
            Guid? boardId;
            string? boardName;
            if (source == OrchestratorSessionSource.Card)
            {
                cardId = session.CardId;
                cardIdentifier = session.Card.Identifier;
                cardTitle = session.Card.Title;
                boardId = session.Card.BoardId;
                boardName = session.Card.Board.Name;
            }
            else if (openTask!.CardId is Guid taskCardId)
            {
                if (!taskCards.TryGetValue(taskCardId, out var taskCard)
                    || !CardInScope(taskCard.TrackerKind, taskCard.ProjectPath))
                    continue;
                cardId = taskCard.Id;
                cardIdentifier = taskCard.Identifier;
                cardTitle = taskCard.Title;
                boardId = taskCard.BoardId;
                boardName = taskCard.BoardName;
            }
            else
            {
                cardId = null;
                cardIdentifier = null;
                cardTitle = null;
                boardId = null;
                boardName = null;
            }

            var attempt = session.RunAttempts
                .OrderByDescending(a => a.AttemptNumber)
                .FirstOrDefault();
            var live = false;
            var lastSequence = 0L;
            if (_runtime is not null && _runtime.TryGetLiveMetadata(session.Id, out var metadata))
            {
                live = true;
                lastSequence = metadata.LastSequence;
            }

            var fromTask = source == OrchestratorSessionSource.Delegation;
            var dto = new OrchestratorRunningSessionDto(
                session.Id,
                source,
                Depth: 0,
                cardId,
                cardIdentifier,
                cardTitle,
                boardId,
                boardName,
                openTask is null ? null : ToRunningTaskDto(openTask),
                session.DefinitionName,
                session.AgentKind.ToString(),
                session.Status.ToString(),
                fromTask ? null : attempt?.Id,
                fromTask ? 0 : session.RunAttempts.Count,
                fromTask ? null : attempt?.AttemptNumber,
                fromTask ? null : attempt?.Phase.ToString(),
                session.StartedAt,
                session.LastSeenAt,
                fromTask ? null : attempt?.LastEventAt,
                Math.Max(0, (long)(now - session.StartedAt).TotalSeconds),
                fromTask ? openTask!.TokensIn : attempt?.TokenUsage?.TokensIn ?? 0,
                fromTask ? openTask!.TokensOut : attempt?.TokenUsage?.TokensOut ?? 0,
                fromTask ? openTask!.CostUsd : attempt?.TokenUsage?.CostUsd ?? 0,
                live,
                lastSequence);
            candidates.Add(new RunningFamilyRow(dto, session.StartedAt, openTask?.Id, openTask?.ParentTaskId));
        }

        var running = OrderRunningFamilies(candidates, parentByTaskId);
        var runningCardSessions = running.Count(r => r.Source == OrchestratorSessionSource.Card);
        var runningDelegateSessions = running.Count(r => r.Source == OrchestratorSessionSource.Delegation);

        var retryItems = retryQueue
            .Select(retry => new OrchestratorRetryQueueItemDto(
                OrchestratorRetrySource.Card,
                retry.CardId,
                retry.Card.Identifier,
                retry.Card.Title,
                retry.Card.BoardId,
                retry.Card.Board.Name,
                Task: null,
                retry.AttemptCount,
                retry.MaxAttempts,
                retry.NextRetryAt,
                retry.LastAttemptAt,
                retry.LastError))
            .Concat(retryTaskRows.Select(task => new OrchestratorRetryQueueItemDto(
                OrchestratorRetrySource.Delegation,
                task.CardId,
                task.CardIdentifier,
                task.CardTitle,
                task.BoardId,
                task.BoardName,
                new OrchestratorRetryTaskDto(
                    task.Id,
                    DelegationReportFormatter.Short(task.Id),
                    task.Title),
                task.Attempt,
                task.MaxAttempts,
                NextRetryAt: null,
                LastAttemptAt: null,
                task.FailureReason)))
            .ToList();

        var totals = new OrchestratorStateTotalsDto(
            usage.TokensIn,
            usage.TokensOut,
            usage.CostUsd,
            running.Sum(s => s.RuntimeSeconds));
        var limits = new OrchestratorStateLimitsDto(
            _settings.PollIntervalSeconds,
            _settings.MaxDispatchesPerTick,
            _settings.FailureBackoffBaseMs,
            _settings.FailureBackoffMaxMs,
            _settings.StartingSessionGraceSeconds);

        return new OrchestratorStateDto(
            _controlState.IsPaused,
            _settings.Enabled,
            now,
            running.Count,
            runningCardSessions,
            runningDelegateSessions,
            retryItems.Count,
            totals,
            limits,
            running,
            retryItems);
    }

    public OrchestratorPauseResult Pause() => new(_controlState.Pause());

    public OrchestratorPauseResult Resume() => new(_controlState.Resume());

    private bool CardInScope(TrackerKind trackerKind, string? localRepositoryPath)
    {
        if (string.IsNullOrWhiteSpace(_settings.InternalTrackerRepositoryPathPrefix))
            return true;
        return trackerKind != TrackerKind.Internal
            || (localRepositoryPath != null
                && localRepositoryPath.StartsWith(_settings.InternalTrackerRepositoryPathPrefix));
    }

    private static OrchestratorRunningTaskDto ToRunningTaskDto(OpenRunningTask task) =>
        new(
            task.Id,
            DelegationReportFormatter.Short(task.Id),
            task.Title,
            task.Role,
            task.Status,
            task.Kind,
            task.RootTaskId,
            task.ParentTaskId,
            task.AgentName);

    private static List<OrchestratorRunningSessionDto> OrderRunningFamilies(
        List<RunningFamilyRow> rows,
        IReadOnlyDictionary<Guid, Guid?> parentByTaskId)
    {
        var presentByTaskId = rows
            .Where(r => r.TaskId != null && r.Dto.Source != OrchestratorSessionSource.Card)
            .GroupBy(r => r.TaskId!.Value)
            .ToDictionary(g => g.Key, g => g.First());

        Guid? NearestPresentAncestor(Guid? parentId)
        {
            var seen = new HashSet<Guid>();
            while (parentId is Guid id && seen.Add(id))
            {
                if (presentByTaskId.ContainsKey(id))
                    return id;
                if (!parentByTaskId.TryGetValue(id, out parentId))
                    return null;
            }

            return null;
        }

        var roots = new List<RunningFamilyRow>();
        var children = new Dictionary<Guid, List<RunningFamilyRow>>();
        foreach (var row in rows)
        {
            if (row.Dto.Source == OrchestratorSessionSource.Card || row.TaskId is null)
            {
                roots.Add(row);
                continue;
            }

            var ancestor = NearestPresentAncestor(row.ParentTaskId);
            if (ancestor is null)
            {
                roots.Add(row);
                continue;
            }

            if (!children.TryGetValue(ancestor.Value, out var siblings))
            {
                siblings = [];
                children[ancestor.Value] = siblings;
            }

            siblings.Add(row);
        }

        roots.Sort((a, b) => b.StartedAt.CompareTo(a.StartedAt));
        foreach (var siblings in children.Values)
            siblings.Sort((a, b) => a.StartedAt.CompareTo(b.StartedAt));

        var ordered = new List<OrchestratorRunningSessionDto>(rows.Count);
        void Emit(RunningFamilyRow row, int depth)
        {
            ordered.Add(row.Dto with { Depth = row.Dto.Source == OrchestratorSessionSource.Card ? 0 : depth });
            if (row.TaskId is Guid taskId && children.TryGetValue(taskId, out var kids))
            {
                foreach (var kid in kids)
                    Emit(kid, depth + 1);
            }
        }

        foreach (var root in roots)
            Emit(root, 0);

        return ordered;
    }

    private sealed record RunningFamilyRow(
        OrchestratorRunningSessionDto Dto,
        DateTime StartedAt,
        Guid? TaskId,
        Guid? ParentTaskId);

    internal async Task<Guid?> TryClaimCardAsync(
        Guid cardId,
        Guid concurrencyToken,
        string definitionName,
        AgentKind agentKind,
        int cols,
        int rows,
        DateTime utcNow,
        CancellationToken ct,
        Guid? tuiProfileRevisionId = null,
        string? effectiveModelId = null,
        string? delegationTokenHash = null,
        string? composedStamp = null)
    {
        await using var transaction = await _unitOfWork.BeginAsync(ct, joinExisting: false);
        var card = await _store.FindUnclaimedCardAsync(cardId, ct);

        if (card is null || card.ConcurrencyToken != concurrencyToken)
            return null;

        var session = new AgentSession
        {
            Id = Guid.NewGuid(),
            CardId = card.Id,
            DefinitionName = definitionName,
            AgentKind = agentKind,
            Status = SessionStatus.Starting,
            Cwd = string.Empty,
            Cols = cols,
            Rows = rows,
            CreatedAt = utcNow,
            StartedAt = utcNow,
            LastSeenAt = utcNow,
            TuiProfileRevisionId = tuiProfileRevisionId,
            EffectiveModelId = effectiveModelId,
            DelegationTokenHash = delegationTokenHash,
            ComposedBundleStamp = composedStamp,
        };
        _store.AddSession(session);
        await _unitOfWork.SaveAsync(ct);

        card.OwnerSessionId = session.Id;
        card.ConcurrencyToken = Guid.NewGuid();
        card.UpdatedAt = utcNow;

        if (!await _store.SaveClaimAsync(ct))
        {
            await transaction.RollbackAsync(ct);
            return null;
        }

        await transaction.CommitAsync(ct);
        return session.Id;
    }

    private async Task<int> ReconcileAsync(DateTime utcNow, CancellationToken ct)
    {
        var activeStatuses = ActiveSessionStatuses();
        var claimedCards = await _store.ReadClaimedCardsAsync(ct);

        var reconciled = 0;
        var changedCards = new List<CardChangedNotification>();
        var queueRemovals = new List<AgentQueueRemoval>();
        foreach (var card in claimedCards)
        {
            ct.ThrowIfCancellationRequested();
            if (card.OwnerSession is null)
            {
                ClearCardClaim(card, utcNow);
                reconciled++;
                continue;
            }

            if (DirectResumeCancellation.IsPending(card.OwnerSession)
                || (card.OwnerSession.Status == SessionStatus.Starting
                    && _launchQueue.OwnsGeneration(card.OwnerSession.Id, card.OwnerSession.StartedAt)))
                continue;

            if (card.BoardColumn.IsActive
                && CardLifecycleTransitions.LatestAttemptSucceeded(card)
                && CardLifecycleTransitions.TryMoveToReview(card, utcNow))
            {
                changedCards.Add(new CardChangedNotification(card.BoardId, card.Id));
                // Review ends the card's stay in its agent's queue — a finished card left
                // enqueued re-spawns a session on the next agent start (CARD-0001 respawn loop).
                var queueRemoval = await CardLifecycleTransitions.DequeueFinishedCardAsync(_store.ReadOtherQueuedCardsAsync, card, utcNow, ct);
                if (queueRemoval is not null)
                    queueRemovals.Add(queueRemoval);
                if (!activeStatuses.Contains(card.OwnerSession.Status))
                {
                    ClearCardClaim(card, utcNow);
                }
                else if (!await HasLiveRuntimeSessionAsync(card.OwnerSession, ct))
                {
                    await TryReconcileMissingRuntimeAsync(card, card.OwnerSession.Status, SessionStatus.Stopped,
                        utcNow, scheduleRetry: false, ct);
                }

                reconciled++;
                continue;
            }

            if (card.BoardColumn.IsTerminal && activeStatuses.Contains(card.OwnerSession.Status))
            {
                if (await _sessionService.TryStopTerminalCardGenerationAsync(card, utcNow, ct))
                    reconciled++;
                continue;
            }

            if (ShouldProbeMissingRuntime(card.OwnerSession, utcNow)
                && !await HasLiveRuntimeSessionAsync(card.OwnerSession, ct))
            {
                if (await TryReconcileMissingRuntimeAsync(card, card.OwnerSession.Status, SessionStatus.Failed,
                        utcNow, scheduleRetry: true, ct))
                    reconciled++;
                continue;
            }

            if (!activeStatuses.Contains(card.OwnerSession.Status))
            {
                ClearCardClaim(card, utcNow);
                reconciled++;
            }
        }

        if (reconciled > 0)
        {
            await _unitOfWork.SaveAsync(ct);
            foreach (var changedCard in changedCards.Distinct())
            {
                await _eventBus.PublishToAllAsync(
                    "CardChanged",
                    new { boardId = changedCard.BoardId, cardId = changedCard.CardId },
                    ct);
            }

            foreach (var queueRemoval in queueRemovals)
                await CardLifecycleTransitions.PublishQueueRemovalAsync(_eventBus, queueRemoval, ct);
        }

        return reconciled;
    }

    private async Task<IReadOnlyList<DispatchCandidate>> LoadEligibleCandidatesAsync(
        DateTime utcNow,
        CancellationToken ct)
    {
        var activeStatuses = ActiveSessionStatuses();
        var rows = await _store.ReadEligibleCandidatesAsync(utcNow, activeStatuses, ct);

        return rows
            .OrderBy(c => CardRanking.OrderKey(c.Importance, c.Urgency, c.DueAt, c.Position, c.CreatedAt, utcNow))
            .ToList();
    }

    private async Task<StartAgentSessionRequest?> PrepareStartRequestAsync(
        DispatchCandidate candidate,
        DateTime utcNow,
        CancellationToken ct)
    {
        try
        {
            return new StartAgentSessionRequest(
                candidate.CardId,
                _agentRegistry.Settings.DefaultDefinition,
                AgentKind.Raw,
                BuildPrompt(candidate),
                _settings.DefaultCols,
                _settings.DefaultRows,
                BoardWorkflowDefinitionId: candidate.WorkflowDefinitionId,
                UseWorkflowPrompt: IsMarkdownWorkflow(candidate.WorkflowContent));
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Failed to prepare card {CardId} for dispatch", candidate.CardId);
            await ScheduleFailureAsync(candidate.CardId, ex.Message, utcNow, ct);
            await _unitOfWork.SaveAsync(ct);
            return null;
        }
    }

    private async Task<DispatchLaunchResolution> ResolveDispatchLaunchAsync(
        DispatchCandidate candidate,
        StartAgentSessionRequest request,
        CancellationToken ct)
    {
        if (candidate.AssignedAgentId is { } assignedAgentId)
        {
            var agent = await _store.FindAgentAsync(assignedAgentId, ct);
            if (agent is not null)
            {
                var composition = await _launchComposer.ComposeForAgentAsync(agent, ct);
                var launch = await AgentLaunchResolution.ResolveForAgentAsync(
                    agent,
                    _agentRegistry,
                    _launchResolver,
                    new AgentLaunchOptions(
                        Cwd: null,
                        Cols: request.Cols,
                        Rows: request.Rows,
                        ExtraArgs: composition.ExtraArgs,
                        GrokRulesPayload: composition.GrokRulesPayload,
                        CommandLineBudgetChars: composition.CommandLineBudgetChars,
                        ExtraEnv: composition.ExtraEnv),
                    ct,
                    _apiKeyEnvResolver);
                return new DispatchLaunchResolution(
                    launch, composition.DelegationTokenHash, composition.ComposedStamp);
            }
        }

        var credential = MintCardDelegationCredential();
        var defaultLaunch = await AgentLaunchResolution.ResolveDefaultAsync(
            _agentRegistry,
            _launchResolver,
            new AgentLaunchOptions(
                Cwd: null,
                Cols: request.Cols,
                Rows: request.Rows,
                ExtraArgs: null,
                ExtraEnv: credential.ExtraEnv),
            ct,
            _apiKeyEnvResolver);
        return new DispatchLaunchResolution(defaultLaunch, credential.DelegationTokenHash, null);
    }

    private AgentLaunchComposition MintCardDelegationCredential()
    {
        var (token, hash) = AgentTaskService.NewToken();
        return new AgentLaunchComposition(
            new Dictionary<string, string>
            {
                ["ANTIPHON_API"] = _delegationSettings.ApiBaseUrl,
                ["ANTIPHON_TASK_TOKEN"] = token,
            },
            [],
            hash,
            null);
    }

    private sealed record DispatchLaunchResolution(
        ResolvedAgentTuiLaunch Launch,
        string DelegationTokenHash,
        string? ComposedStamp);

    private static void ClearCardClaim(Card card, DateTime utcNow)
    {
        card.OwnerSessionId = null;
        card.OwnerSession = null;
        card.ConcurrencyToken = Guid.NewGuid();
        card.UpdatedAt = utcNow;
    }

    private static string BuildPrompt(DispatchCandidate candidate)
    {
        var prompt = $"""
            Work on card {candidate.Identifier}: {candidate.Title}

            Description:
            {candidate.Description}
            """;

        if (string.IsNullOrWhiteSpace(candidate.WorkflowContent)
            || IsMarkdownWorkflow(candidate.WorkflowContent))
            return prompt;

        var workflow = WorkflowDefinitionParser.ParseYamlDefinition(candidate.WorkflowContent);
        var stages = string.Join(
            Environment.NewLine,
            workflow.Stages.Select(stage => $"- {stage.Name} ({stage.ExecutorType})"));
        return string.IsNullOrWhiteSpace(stages)
            ? prompt
            : $"""
                {prompt}

                Workflow: {workflow.Name}
                {stages}
                """;
    }

    private static bool IsMarkdownWorkflow(string? content) =>
        !string.IsNullOrWhiteSpace(content)
        && content.TrimStart().StartsWith("---", StringComparison.Ordinal)
        && WorkflowDefinitionLoader.TryParseContent(content, out _, out _);

    private static SessionStatus[] ActiveSessionStatuses() =>
        [SessionStatus.Starting, SessionStatus.Running, SessionStatus.Stopping];

    private bool ShouldRunTrackerSync(DateTime utcNow)
    {
        var intervalMinutes = _settings.TrackerSyncIntervalMinutes;
        if (intervalMinutes <= 0)
            return true;

        var last = _controlState.LastTrackerSyncAt;
        if (last is null)
            return true;

        return utcNow - last.Value >= TimeSpan.FromMinutes(intervalMinutes);
    }

    private bool ShouldProbeMissingRuntime(AgentSession session, DateTime utcNow)
    {
        if (!ActiveSessionStatuses().Contains(session.Status))
            return false;
        if (session.Status != SessionStatus.Starting)
            return true;

        var grace = TimeSpan.FromSeconds(Math.Max(1, _settings.StartingSessionGraceSeconds));
        return utcNow - session.LastSeenAt >= grace;
    }

    private DateTime UtcNow() => _timeProvider.GetUtcNow().UtcDateTime;

    private async Task<bool> HasLiveRuntimeSessionAsync(AgentSession session, CancellationToken ct)
    {
        try
        {
            // CARD-0679 (review 87af1bf6): a phone-home session whose liveness is unknown (stale
            // inventory, reconnect gap, no catch-up List since start) is not missing; only a
            // confirmed absence fails it.
            if (_runtime is not null)
                return _runtime.IsLiveOrUnknown(session.Id, session.RunnerId);

            await _sessionService.SendInputAsync(session.Id, string.Empty, ct);
            return true;
        }
        catch (NotFoundException)
        {
            return false;
        }
    }

    private sealed record CardChangedNotification(Guid BoardId, Guid CardId);

    private async Task ScheduleFailureAsync(Guid cardId, string error, DateTime utcNow, CancellationToken ct)
    {
        var schedule = await _store.GetOrCreateRetryScheduleAsync(cardId, ct);
        _retryScheduler.ApplyFailure(schedule, error, utcNow);
    }

    private async Task<bool> TryReconcileMissingRuntimeAsync(
        Card card, SessionStatus expectedStatus, SessionStatus outcome, DateTime utcNow, bool scheduleRetry, CancellationToken ct)
    {
        var owner = card.OwnerSession!;
        var failed = outcome == SessionStatus.Failed;
        await using var transaction = await _unitOfWork.BeginAsync(ct);
        // The runner call runs outside the transaction. Its generation and expected status
        // must still hold before moving the session, canceling its attempt or releasing the card.
        var changed = await _store.ReconcileRuntimeAsync(owner.Id, owner.StartedAt, expectedStatus, outcome,
            failed ? utcNow : owner.EndedAt ?? utcNow, utcNow,
            failed ? AgentSessionService.MissingRuntimeReason : null, ct);

        if (changed != 1)
            return false;

        if (failed)
        {
            var attempt = await _store.FindActiveAttemptAsync(owner.Id, ct);

            if (attempt is not null && !RunAttemptStateMachine.IsTerminal(attempt.Phase))
            {
                RunAttemptStateMachine.Transition(attempt, RunPhase.Canceled, utcNow);
                attempt.ErrorDetails = AgentSessionService.MissingRuntimeReason;
            }
        }
        if (scheduleRetry)
            await ScheduleFailureAsync(card.Id, AgentSessionService.MissingRuntimeReason, utcNow, ct);
        ClearCardClaim(card, utcNow);
        await _unitOfWork.SaveAsync(ct);
        await transaction.CommitAsync(ct);
        return true;
    }
}
