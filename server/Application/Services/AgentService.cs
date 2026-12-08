using System.Data;
using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Exceptions;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.SessionRunner.Contracts;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Npgsql;

namespace Antiphon.Server.Application.Services;

public sealed class AgentService
{
    private static readonly SessionStatus[] LiveSessionStatuses =
        [SessionStatus.Starting, SessionStatus.Running, SessionStatus.Stopping];

    private const string CreateFailedMessage =
        "Agent could not be created because another operation changed agent data.";

    /// <summary>
    /// Attempts at deriving a free slug/board/project name before giving up. Each retry sees one
    /// more committed row, so contention would have to be extreme to exhaust this.
    /// </summary>
    private const int GeneratedNameAttempts = 5;

    private readonly AppDbContext _db;
    private readonly CardWorkflowRunFactory _workflowRunFactory;
    private readonly IEventBus _eventBus;
    private readonly TimeProvider _timeProvider;
    private readonly IDirectoryWriter _directoryWriter;
    private readonly PhoneHomeLaunchPolicy? _phoneHome;
    private readonly ILogger<AgentService> _logger;
    private readonly AgentWorkspaceProvisioner? _workspace;
    private readonly ContextWindowSettings _contextWindow;
    private readonly ISessionRunnerClient? _runnerClient;
    private readonly SessionRunnerSettings _runnerSettings;
    private readonly PolicyRefreshSettings _policyRefresh;
    private readonly AgentPinnedInstructionService? _pins;
    private readonly IDelegateSessionStopper? _sessions;
    private readonly AgentSessionRuntime? _runtime;
    private readonly SessionStateStore? _states;
    private readonly ISessionRunnerDirectory? _runnerDirectory;
    private readonly IHerdrLane _herdr;

    /// <summary>
    /// CARD-1190 test seam. Runs after the specialist delete commits its session-then-agent
    /// locks and before the unlocked kill. Production leaves it null.
    /// </summary>
    internal Func<CancellationToken, Task>? SpecialistDeleteBeforeUnlockedKill { get; set; }

    private readonly record struct DeleteTarget(Guid SessionId, DateTime Generation);

    public AgentService(
        AppDbContext db,
        CardWorkflowRunFactory workflowRunFactory,
        IEventBus eventBus,
        TimeProvider timeProvider,
        IDirectoryWriter directoryWriter,
        ILogger<AgentService> logger,
        // Optional so the many harnesses that construct this service by hand keep compiling; without
        // it an agent is simply created without its CLAUDE.md floor, which the next launch writes.
        AgentWorkspaceProvisioner? workspace = null,
        IOptions<ContextWindowSettings>? contextWindow = null,
        ISessionRunnerClient? runnerClient = null,
        IOptions<SessionRunnerSettings>? runnerSettings = null,
        IOptions<SupervisionSettings>? supervision = null,
        AgentPinnedInstructionService? pins = null,
        // CARD-0604 D-2: optional for the same reason the rest are - a harness without it simply
        // cannot create a runner-bound agent, which is the safe direction.
        PhoneHomeLaunchPolicy? phoneHome = null,
        // CARD-0691 D-5: delete stops the agent's live session first. Optional for the same reason;
        // a harness without it cannot delete an agent whose session is live (409), never orphans one.
        IDelegateSessionStopper? sessions = null,
        AgentSessionRuntime? runtime = null,
        SessionStateStore? states = null,
        // CARD-1235: answers the live overlay of sessions bound to a phone-home runner. Optional for
        // the same reason; without it such a session's runner state stays unknown.
        ISessionRunnerDirectory? runnerDirectory = null,
        // Herdr boundary: optional for hand-built harnesses, which get a lane over this service's own context.
        IHerdrLane? herdrLane = null)
    {
        _states = states;
        _runnerDirectory = runnerDirectory;
        _herdr = herdrLane ?? HerdrLane.ForContext(new HerdrLaneStore(db));
        _phoneHome = phoneHome;
        _sessions = sessions;
        _runtime = runtime;
        _db = db;
        _workflowRunFactory = workflowRunFactory;
        _eventBus = eventBus;
        _timeProvider = timeProvider;
        _directoryWriter = directoryWriter;
        _logger = logger;
        _workspace = workspace;
        _contextWindow = contextWindow?.Value ?? new ContextWindowSettings();
        _runnerClient = runnerClient;
        _runnerSettings = runnerSettings?.Value ?? new SessionRunnerSettings();
        _policyRefresh = supervision?.Value.PolicyRefresh ?? new PolicyRefreshSettings();
        _pins = pins;
    }

    public async Task<IReadOnlyList<AgentSummaryDto>> GetAllAsync(CancellationToken ct)
    {
        var agents = await _db.Agents
            .AsNoTracking()
            .Include(a => a.DefaultWorkflowTemplate)
            .Include(a => a.Board)
            .Include(a => a.QueueCards)
            .Include(a => a.TuiProfile)!.ThenInclude(p => p!.ActiveRevision)
            .OrderBy(a => a.Name)
            .ToListAsync(ct);

        var liveSessions = await LoadLiveSessionsAsync(agents.Select(a => a.PersistentSessionId), ct);
        var supervision = await LoadSupervisionAsync(agents.Select(a => a.Id), ct);
        // One query for every agent's attachments (CARD-0058 slice 6) — the list's drift badges are
        // otherwise N queries. Explicit rather than an Include for the same reason the launch paths
        // are: a missing include reads as "no attachments" and would clear every badge on the page.
        var attachments = await AgentBundleAttachments.LoadAsync(
            new AgentBundleAttachmentStore(_db), [.. agents.Select(a => a.Id)], _logger, ct);
        var runningSessionIds = liveSessions.Values
            .Where(session => session.Dto.Status == SessionStatus.Running)
            .Select(session => session.Dto.Id)
            .ToList();
        var working = _states is not { Enabled: true }
            ? await SessionMessageQueueService.IsWorkingBatchAsync(_db, runningSessionIds, ct)
            : await _states.IsWorkingBatchAsync(runningSessionIds, ct);
        var lastRefreshed = await LoadLastRefreshedAtAsync(agents.Select(a => a.Id), ct);
        var result = new List<AgentSummaryDto>(agents.Count);
        foreach (var a in agents)
        {
            var live = ResolveLiveSession(liveSessions, a.PersistentSessionId);
            result.Add(ToSummaryDto(
                a,
                live?.Dto,
                supervision.GetValueOrDefault(a.Id),
                live is { Dto.Status: SessionStatus.Running } && working.GetValueOrDefault(live.Dto.Id),
                DriftOf(
                    a, live, Compose(a, attachments.GetValueOrDefault(a.Id, [])),
                    lastRefreshed.TryGetValue(a.Id, out var refreshedAt) ? refreshedAt : null)));
        }
        return result;
    }

    /// <summary>
    /// What this agent's NEXT launch will compose (CARD-0058) — the same call
    /// <c>AgentControlService</c> makes, so the UI and the launch can never disagree about which
    /// bundles an agent carries. Recomputed per request; nothing composed is stored.
    /// </summary>
    private static ComposedInstructions Compose(Agent agent, IReadOnlyList<string> attachedKeys) =>
        InstructionBundleComposer.Compose(attachedKeys, AgentReplyStyles.ComposedKey(agent.ReplyStyle));

    /// <summary>
    /// Drift: the live session was launched carrying something other than what the repo composes
    /// now (bundles) or than the instruction files under cwd (CARD-0334). No live session, or a
    /// session with no recorded stamp, is NO EVIDENCE — never drift. CARD-0213: an attached
    /// operator pane writes both stamps null on purpose; null here is "unknown", not out of date.
    /// </summary>
    private PolicyDrift DriftOf(
        Agent agent, LiveSession? live, ComposedInstructions current, DateTime? lastRefreshedAt = null)
    {
        var mode = agent.PolicyRefreshMode ?? PolicyRefreshMode.Auto;
        if (live is null)
            return PolicyDrift.None with { Mode = mode, LastRefreshedAt = lastRefreshedAt };

        var files = InstructionFileStamps.Compute(
            agent.WorkingDirectory,
            _policyRefresh.InstructionFiles ?? PolicyRefreshSettings.DefaultInstructionFiles);
        return PolicyDrift.Of(
            live.BundleStamp,
            current.StampLine,
            live.FileStamp,
            files.StampLine,
            mode,
            lastRefreshedAt);
    }

    /// <summary>
    /// The transcript-derived "mid-turn right now" signal for a live session — what the agent
    /// cards render as Working (with a spinner). Status=Running only means "started".
    /// </summary>
    private async Task<bool> IsSessionWorkingAsync(AgentSessionSummaryDto? live, CancellationToken ct) =>
        live is { Status: SessionStatus.Running }
        && (_states is not { Enabled: true } ? await SessionMessageQueueService.IsWorkingAsync(_db, live.Id, ct)
            : await _states.IsWorkingAsync(live.Id, ct));

    public async Task<AgentDetailDto> GetByIdAsync(Guid id, CancellationToken ct)
    {
        var agent = await LoadAgentDetailAsync(id, asNoTracking: true, ct);
        var liveSessions = await LoadLiveSessionsAsync([agent.PersistentSessionId], ct);
        var supervision = (await LoadSupervisionAsync([agent.Id], ct)).GetValueOrDefault(agent.Id);
        var live = ResolveLiveSession(liveSessions, agent.PersistentSessionId);
        var attachedKeys = await AgentBundleAttachments.LoadAsync(new AgentBundleAttachmentStore(_db), agent.Id, _logger, ct);
        var lastRefreshed = await LoadLastRefreshedAtAsync([agent.Id], ct);
        return ToDetailDto(
            agent, live?.Dto, supervision, await IsSessionWorkingAsync(live?.Dto, ct), live, attachedKeys,
            lastRefreshed.TryGetValue(agent.Id, out var refreshedAt) ? refreshedAt : null);
    }

    /// <summary>
    /// CARD-0214. Creates the agent's stored working directory if it is missing. The path is
    /// never taken from the caller — only the configured <see cref="Agent.WorkingDirectory"/>
    /// is created, which is the whole of the security boundary for this fix action.
    /// </summary>
    public async Task<EnsureWorkingDirectoryResultDto> EnsureWorkingDirectoryAsync(Guid id, CancellationToken ct)
    {
        var agent = await _db.Agents.AsNoTracking().FirstOrDefaultAsync(a => a.Id == id, ct)
            ?? throw new NotFoundException(nameof(Agent), id);

        var workingDirectory = agent.WorkingDirectory.Trim();
        if (string.IsNullOrWhiteSpace(workingDirectory))
            throw new ValidationException(nameof(Agent.WorkingDirectory), "Working directory is required.");

        try
        {
            _directoryWriter.CreateDirectory(workingDirectory);
        }
        catch (Exception ex) when (
            ex is IOException
            or UnauthorizedAccessException
            or NotSupportedException
            or ArgumentException
            or PathTooLongException)
        {
            throw new ValidationException(
                nameof(Agent.WorkingDirectory),
                $"Could not create working directory '{workingDirectory}': {ex.Message}");
        }

        _logger.LogInformation(
            "Ensured working directory {WorkingDirectory} for agent {AgentId} ({AgentName})",
            workingDirectory, agent.Id, agent.Name);

        return new EnsureWorkingDirectoryResultDto(agent.Id, workingDirectory);
    }

    public async Task<IReadOnlyList<AgentIncidentDto>> GetIncidentsAsync(Guid agentId, int take, CancellationToken ct)
    {
        _ = await _db.Agents.AsNoTracking().FirstOrDefaultAsync(a => a.Id == agentId, ct)
            ?? throw new NotFoundException(nameof(Agent), agentId);

        return await _db.AgentIncidents
            .AsNoTracking()
            .Where(i => i.AgentId == agentId)
            .OrderByDescending(i => i.CreatedAt)
            .Take(Math.Clamp(take, 1, 200))
            .Select(i => new AgentIncidentDto(
                i.Id, i.AgentId!.Value, i.SessionId, i.Kind, i.Severity, i.Message, i.ExitCode, i.FailureReason, i.CreatedAt, i.ExitSignal))
            .ToListAsync(ct);
    }

    private async Task<Dictionary<Guid, AgentSupervisionDto>> LoadSupervisionAsync(
        IEnumerable<Guid> agentIds, CancellationToken ct)
    {
        var ids = agentIds.Distinct().ToList();
        if (ids.Count == 0)
            return [];

        return await _db.AgentSupervisionStates
            .AsNoTracking()
            .Where(s => ids.Contains(s.AgentId))
            .ToDictionaryAsync(
                s => s.AgentId,
                s => new AgentSupervisionDto(
                    s.Suspended, s.ConsecutiveFailures, s.NextRestartAt, s.LastEscalationTier,
                    s.HerdrConsecutiveFailures, s.HerdrFailureHeldAt, s.LastHerdrFailureKind,
                    s.RestartBackoffFailures, s.ContinuityHeldAt, s.ContinuitySessionId, s.ContinuityReason, s.ContinuityEvidence,
                    s.ContinuityResumeFailures),
                ct);
    }

    /// <summary>
    /// A live session as the DTO layer needs it, plus the stamps its launch recorded (CARD-0058
    /// slice 6, CARD-0334 S1). Kept off <see cref="AgentSessionSummaryDto"/> deliberately — the
    /// stamps are inputs to a comparison the server makes, not facts the client has any use for.
    /// CARD-1235: <c>RemoteRunnerId</c> is the phone-home runner that owns the session, read from
    /// the same three columns as <c>ISessionRunnerDirectory.GetBindingAsync</c>; null is local.
    /// </summary>
    private sealed record LiveSession(
        AgentSessionSummaryDto Dto, string? BundleStamp, string? FileStamp, string? RemoteRunnerId = null);

    // Loads the live (Starting/Running/Stopping) AgentSession for each agent's persistent session id,
    // keyed by session id. Stale/ended sessions are excluded so the UI only offers to open a real terminal.
    private async Task<Dictionary<Guid, LiveSession>> LoadLiveSessionsAsync(
        IEnumerable<string?> persistentSessionIds, CancellationToken ct)
    {
        var ids = persistentSessionIds
            .Select(s => Guid.TryParse(s, out var g) ? (Guid?)g : null)
            .Where(g => g is not null)
            .Select(g => g!.Value)
            .Distinct()
            .ToList();
        if (ids.Count == 0)
            return [];

        var sessions = await _db.AgentSessions
            .AsNoTracking()
            .Where(s => ids.Contains(s.Id) && LiveSessionStatuses.Contains(s.Status))
            .Select(s => new LiveSession(
                new AgentSessionSummaryDto(
                    s.Id,
                    s.DefinitionName,
                    s.AgentKind,
                    s.Status,
                    s.Cwd,
                    s.CreatedAt,
                    s.StartedAt,
                    s.LastSeenAt,
                    s.EndedAt,
                    s.ExitCode,
                    s.FailureReason,
                    s.TuiProfileRevisionId,
                    s.EffectiveModelId,
                    null,
                    null,
                    null,
                    null,
                    null,
                    null,
                    s.TerminationSource, s.ExitSignal, SessionExitEvidence.ReadIntent(s.ExitStopIntentJson)),
                s.ComposedBundleStamp,
                s.InstructionFileStamp,
                s.RunnerId != null && s.RunnerStoreId != null && s.RunnerCwd != null ? s.RunnerId : null))
            .ToListAsync(ct);

        var fullness = await SessionContextUsage.LoadFullnessAsync(
            new SessionContextUsageStore(_db),
            sessions.Select(s => (s.Dto.Id, s.Dto.EffectiveModelId, s.Dto.AgentKind)).ToList(),
            _contextWindow,
            _logger,
            ct);

        var result = sessions.ToDictionary(
            s => s.Dto.Id,
            s =>
            {
                if (!fullness.TryGetValue(s.Dto.Id, out var snapshot))
                    return s;
                return s with
                {
                    Dto = s.Dto with
                    {
                        ContextFullness = snapshot.Fullness,
                        ContextFullnessState = snapshot.State,
                    },
                };
            });
        await AttachRunnerLiveStateAsync(result, ct);
        return result;
    }

    /// <summary>
    /// CARD-0180 S4: overlay runner bind state onto live session DTOs. A runner that does not
    /// answer leaves <c>TranscriptBinding</c> null (unknown) — never guessed as unbound.
    /// CARD-1235: each session is answered by the runner that owns it — the local runner's list
    /// for local sessions, the phone-home runner's inventory for remote ones — under one deadline.
    /// A runner that does not answer leaves only its own sessions unknown.
    /// </summary>
    private async Task AttachRunnerLiveStateAsync(
        Dictionary<Guid, LiveSession> liveSessions, CancellationToken ct)
    {
        if (liveSessions.Count == 0)
            return;

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var timeoutSeconds = Math.Max(1, _runnerSettings.ListTimeoutSeconds);
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(timeoutSeconds));
        var reads = liveSessions.Values
            .GroupBy(s => s.RemoteRunnerId)
            .Select(owner => ReadOwnerAsync(
                owner.Key, owner.Select(s => s.Dto.Id).ToHashSet(), timeoutSeconds, timeoutCts.Token, ct))
            .ToList();
        var answers = await Task.WhenAll(reads);

        foreach (var (owned, runnerSessions) in answers)
        {
            if (runnerSessions is null)
                continue;
            foreach (var runner in runnerSessions)
            {
                if (!owned.Contains(runner.SessionId) || !liveSessions.TryGetValue(runner.SessionId, out var live))
                    continue;
                liveSessions[runner.SessionId] = live with { Dto = WithRunnerState(live.Dto, runner) };
            }
        }
    }

    // One owner's list, or null when it is not reachable from here or does not answer in time.
    private async Task<(HashSet<Guid> Owned, IReadOnlyList<SessionRunnerSessionDto>? Sessions)> ReadOwnerAsync(
        string? remoteRunnerId, HashSet<Guid> owned, int timeoutSeconds, CancellationToken timeout, CancellationToken ct)
    {
        try
        {
            if (remoteRunnerId is null)
                return (owned, _runnerClient is null ? null : await _runnerClient.ListAsync(timeout));
            if (_runnerDirectory is null)
                return (owned, null);
            switch (await _runnerDirectory.GetInventoryAsync(remoteRunnerId, timeout))
            {
                case RunnerInventory.Available available:
                    return (owned, available.Sessions);
                case RunnerInventory.Unavailable unavailable:
                    _logger.LogDebug(
                        "Runner {RunnerId} inventory unavailable ({Reason}); live runner state left unknown",
                        remoteRunnerId, unavailable.Reason);
                    return (owned, null);
                default:
                    return (owned, null);
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            _logger.LogWarning(
                "runner {RunnerId} did not list sessions within {TimeoutSeconds}s; live runner state left unknown",
                remoteRunnerId ?? "local", timeoutSeconds);
            return (owned, null);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogDebug(ex, "Runner {RunnerId} unreachable; live runner state left unknown", remoteRunnerId ?? "local");
            return (owned, null);
        }
    }

    private static AgentSessionSummaryDto WithRunnerState(AgentSessionSummaryDto dto, SessionRunnerSessionDto runner)
    {
        var binding = runner.TranscriptBound switch
        {
            true => "bound",
            false when runner.TranscriptUnboundReason == "awaiting-input" => "awaiting-input",
            false => "unbound",
            _ => (string?)null,
        };
        var herdr = string.Equals(runner.Backend, "Herdr", StringComparison.OrdinalIgnoreCase);
        return dto with
        {
            TranscriptBinding = binding ?? dto.TranscriptBinding,
            HerdrAgentStatus = herdr ? runner.AgentStatus : null,
            HerdrAgentStatusSinceUtc = herdr ? runner.AgentStatusSinceUtc : null,
            HerdrOrigin = herdr ? runner.HerdrOrigin : null,
        };
    }

    private static LiveSession? ResolveLiveSession(
        Dictionary<Guid, LiveSession> liveSessions, string? persistentSessionId)
        => Guid.TryParse(persistentSessionId, out var id) && liveSessions.TryGetValue(id, out var session)
            ? session
            : null;

    public async Task<AgentDetailDto> CreateAsync(CreateAgentRequest request, CancellationToken ct)
    {
        ValidateAgentRequest(request.Name, request.WorkingDirectory);
        ValidateAutoCompactOverrides(request.AutoCompactIdleMinutes, request.AutoCompactContextPercent);
        if (!string.IsNullOrWhiteSpace(request.Preset) && AgentPresets.Find(request.Preset) is null)
            throw new ValidationException("preset", $"Unknown agent preset '{request.Preset}'.");
        await EnsureWorkflowTemplateExistsAsync(
            request.DefaultWorkflowTemplateId ?? AgentPresets.Find(request.Preset)?.DefaultWorkflowTemplateId,
            ct);
        await EnsureBoardExistsAsync(request.BoardId, ct);

        // CARD-0160 / CARD-0187: refuse Herdr×unsupported-Kind before the row exists. Channel-bind
        // cannot apply yet (no AgentId); Kind is ClaudeCode until a TuiProfile is applied below —
        // ApplyTuiSelectionAsync may change it, so the Kind gate re-runs after that when needed.
        var createBackend = request.SessionBackend ?? SessionBackend.PtyHost;
        _herdr.ValidateSessionBackendPairing(createBackend, AgentKind.ClaudeCode);

        var workingDirectory = request.WorkingDirectory.Trim();

        // Create the working directory before persisting so a failed mkdir doesn't leave
        // behind an agent pointing at a directory that was never created.
        if (request.CreateWorkingDirectory)
            _directoryWriter.CreateDirectory(workingDirectory);

        var agentName = request.Name.Trim();

        // CARD-0604 D-2: a runner id is admitted only if it is the one configured phone-home
        // runner. Anything else is a 422 at create rather than a session that never launches.
        var runnerId = string.IsNullOrWhiteSpace(request.RunnerId) ? null : request.RunnerId.Trim();
        if (runnerId is not null && _phoneHome?.IsRunnerBound(runnerId) != true)
            throw new ValidationException("runnerId", $"Unknown or disabled session runner '{runnerId}'.");

        // The slug, board name and project name are each picked by asking "is this taken?" and then
        // inserting, which races their unique indexes: two agents created with the same name at the
        // same moment both see it free and both insert. The loser retries, and by then the winner's
        // row is visible, so the retry derives the "-2" variant instead of failing the request.
        for (var attempt = 1; ; attempt++)
        {
            var now = UtcNow();

            // An explicit board wins. Otherwise inherit the project's only board, refuse to guess
            // among several, or create the first project board for a previously unknown directory.
            Board board;
            Project project;
            var boardCreated = false;
            if (request.BoardId is { } requestedBoardId)
            {
                board = await _db.Boards
                    .Include(b => b.Project)
                    .FirstOrDefaultAsync(b => b.Id == requestedBoardId, ct)
                    ?? throw new NotFoundException(nameof(Board), requestedBoardId);
                project = board.Project;

                if (!PathsMatch(project.LocalRepositoryPath, workingDirectory))
                {
                    _logger.LogInformation(
                        "Agent {AgentName} uses board {BoardId} from project path {ProjectPath} while working in {WorkingDirectory}",
                        agentName, board.Id, project.LocalRepositoryPath, workingDirectory);
                }
            }
            else
            {
                var resolved = await FindProjectForWorkingDirectoryAsync(workingDirectory, ct);
                if (resolved is null)
                {
                    project = await CreateProjectForWorkingDirectoryAsync(workingDirectory, agentName, now, ct);
                    board = BuildAgentBoard(
                        project,
                        await UniqueBoardNameAsync(project.Id, DeriveProjectName(workingDirectory, agentName), ct),
                        now);
                    _db.Boards.Add(board);
                    boardCreated = true;
                }
                else
                {
                    project = resolved;
                    var candidates = await _db.Boards
                        .Include(b => b.Project)
                        .Where(b => b.ProjectId == project.Id)
                        .OrderBy(b => b.Name)
                        .ToListAsync(ct);
                    if (candidates.Count == 1)
                    {
                        board = candidates[0];
                    }
                    else if (candidates.Count > 1)
                    {
                        throw new ValidationException(
                            nameof(request.BoardId),
                            $"Working directory belongs to project '{project.Name}', which has several boards: "
                            + $"{string.Join(", ", candidates.Select(b => b.Name))}. Choose a board.");
                    }
                    else
                    {
                        board = BuildAgentBoard(project, await UniqueBoardNameAsync(project.Id, project.Name, ct), now);
                        _db.Boards.Add(board);
                        boardCreated = true;
                    }
                }
            }

            var applied = AgentPresets.Apply(
                request.Preset,
                request.ModelLevel,
                request.ReplyStyle,
                request.AlwaysOn,
                request.RemoteControlEnabled,
                request.BundleKeys,
                request.SystemPromptAppend,
                request.DefaultWorkflowTemplateId,
                project.Name,
                board.Name,
                project.GitRepositoryUrl,
                workingDirectory);

            var agent = new Agent
            {
                Id = Guid.NewGuid(),
                Name = agentName,
                Slug = await UniqueSlugAsync(Slugify(request.Name), excludeAgentId: null, ct),
                WorkingDirectory = workingDirectory,
                Details = request.Details?.Trim() ?? string.Empty,
                DefaultWorkflowTemplateId = applied.DefaultWorkflowTemplateId,
                AssignmentPolicy = request.AssignmentPolicy,
                Status = AgentStatus.Idle,
                ModelLevel = applied.ModelLevel,
                ReplyStyle = applied.ReplyStyle,
                SessionBackend = request.SessionBackend ?? SessionBackend.PtyHost,
                AlwaysOn = applied.AlwaysOn,
                RemoteControlEnabled = applied.RemoteControlEnabled,
                AutoCompactEnabled = request.AutoCompactEnabled,
                AutoCompactIdleMinutes = request.AutoCompactIdleMinutes,
                AutoCompactContextPercent = request.AutoCompactContextPercent,
                HerdrWorkspaceLabel = NormalizeHerdrLabel(request.HerdrWorkspaceLabel, nameof(request.HerdrWorkspaceLabel)),
                HerdrTabLabel = NormalizeHerdrLabel(request.HerdrTabLabel, nameof(request.HerdrTabLabel)),
                RunnerId = runnerId,
                BoardId = board.Id,
                CreatedAt = now,
                UpdatedAt = now
            };
            if (applied.SystemPromptAppend is { } createAppend)
            {
                ApiKeyPlaceholderInPromptGuard(createAppend);
                agent.SystemPromptAppend = string.IsNullOrWhiteSpace(createAppend) ? null : createAppend;
            }
            await ApplyTuiSelectionAsync(
                agent,
                request.TuiProfileId,
                request.ModelId,
                profileRequired: false,
                ct);
            // Re-check after the profile may have changed Kind (Herdr is Claude/Grok/Codex only).
            _herdr.ValidateSessionBackendPairing(agent.SessionBackend, agent.Kind);
            // CARD-0167 S2. After the profile, so a Codex endpoint is checked against the real kind.
            ApplyProviderEndpoint(agent, request.ProviderEndpointMode, request.ProviderEndpoint, agent.Kind, kindChanged: false);
            RemoteControlPolicy.Require(agent.Kind, agent.RemoteControlEnabled, $"agent '{agent.Name}'");
            RefuseRunnerClaudeRemoteControl(agent.RunnerId, agent.Kind, agent.RemoteControlEnabled);
            _db.Agents.Add(agent);
            if (applied.BundleKeys is { } createBundles)
                await AgentBundleAttachments.SetAsync(new AgentBundleAttachmentStore(_db), agent, createBundles, now, ct);

            try
            {
                await _db.SaveChangesAsync(ct);
            }
            catch (DbUpdateException ex) when (attempt < GeneratedNameAttempts && IsGeneratedNameCollision(ex))
            {
                // SaveChanges is transactional, so nothing landed. Drop the whole attempt and
                // re-derive every generated name against the rows that are now visible.
                _logger.LogDebug(
                    ex,
                    "Generated-name collision creating agent {AgentName} on attempt {Attempt}; retrying",
                    agentName, attempt);
                _db.ChangeTracker.Clear();
                continue;
            }
            catch (DbUpdateConcurrencyException ex)
            {
                throw ConflictFrom(CreateFailedMessage, ex);
            }
            catch (DbUpdateException ex)
            {
                throw ConflictFrom(CreateFailedMessage, ex);
            }

            // The CLAUDE.md floor (CARD-0059), after the row exists so it can name the agent and its
            // job. Never clobbers an unmarked file, so an agent created in a repository checkout gets
            // nothing written — the repo's own CLAUDE.md already serves it. Bindings at create are
            // almost always empty; Start is the reconcile point (CARD-0250).
            _workspace?.Provision(agent, await LoadBoundChannelsAsync(agent.Id, ct));

            if (boardCreated)
                await _eventBus.PublishToAllAsync("BoardChanged", new { boardId = board.Id }, ct);
            await _eventBus.PublishToAllAsync("AgentChanged", new AgentChangedEventDto(agent.Id), ct);

            return await WithProviderEndpointWarningsAsync(await GetByIdAsync(agent.Id, ct), agent, ct);
        }
    }

    public async Task<AgentDetailDto> UpdateAsync(Guid id, UpdateAgentRequest request, CancellationToken ct)
    {
        ValidateAgentRequest(request.Name, request.WorkingDirectory);
        ValidateAutoCompactOverrides(request.AutoCompactIdleMinutes, request.AutoCompactContextPercent);
        await EnsureWorkflowTemplateExistsAsync(request.DefaultWorkflowTemplateId, ct);
        await EnsureBoardExistsAsync(request.BoardId, ct);

        await using var placementTransaction = _db.Database.CurrentTransaction is null
            ? await _db.Database.BeginTransactionAsync(ct) : null;
        var agent = await _herdr.LoadForPlacementEditAsync(id, ct)
            ?? throw new NotFoundException(nameof(Agent), id);

        // CARD-0160 / CARD-0187: resolve the REQUEST's final SessionBackend / Kind BEFORE any field
        // is applied so a Kind change in the same PATCH is checked against Herdr.
        var finalBackend = request.SessionBackend ?? agent.SessionBackend;
        if (request.HerdrTabLabel is not null || request.HerdrWorkspaceLabel is not null
            || finalBackend != agent.SessionBackend
            || (request.BoardId is { } placementBoardId && placementBoardId != agent.BoardId))
            agent.HerdrPlacementEditToken = Guid.NewGuid();
        var finalKind = await ResolveFinalKindAsync(agent, request, ct);
        var specialistIdentityChanged = StandingSpecialistSeatPolicy.IsCheck(agent)
            && (request.Name.Trim() != agent.Name || request.WorkingDirectory.Trim() != agent.WorkingDirectory
                || finalKind != agent.Kind || finalBackend != agent.SessionBackend
                || (request.ModelLevel is { } level && level != agent.ModelLevel)
                || (request.TuiProfileId is { } profile && profile != agent.TuiProfileId)
                || (request.ModelId is { } model && model != agent.ModelId)
                || request.LaunchEnv is not null || request.BundleKeys is not null
                || (request.SystemPromptAppend is { } prompt && prompt != agent.SystemPromptAppend)
                || (request.ReplyStyle is { } style && style != agent.ReplyStyle));
        if (specialistIdentityChanged && await _db.AgentTasks.AsNoTracking().AnyAsync(t => t.AgentId == id
            && (t.Status == AgentTaskStatus.Dispatched || t.Status == AgentTaskStatus.Working || t.Status == AgentTaskStatus.Blocked), ct))
            throw new ConflictException("The specialist still owns active work; execution identity cannot be edited.", "specialist_identity_busy");
        if (StandingSpecialistSeatPolicy.IsAlternate(agent)
            && (finalKind != agent.Kind || finalBackend != SessionBackend.PtyHost
                || (request.ModelLevel is { } alternateLevel && alternateLevel != agent.ModelLevel)
                || request.TuiProfileId is not null || request.ModelId is not null))
            throw new ConflictException("Edit the declared specialist routing to change this alternate's pair.", "specialist_identity_managed");
        _herdr.ValidateSessionBackendPairing(finalBackend, finalKind);
        RemoteControlPolicy.Require(
            finalKind,
            request.RemoteControlEnabled ?? agent.RemoteControlEnabled,
            $"agent '{agent.Name}'");
        RefuseRunnerClaudeRemoteControl(agent.RunnerId, finalKind,
            request.RemoteControlEnabled ?? agent.RemoteControlEnabled);
        // CARD-0167 S2. Against the kind this PATCH leaves the agent with, before any field is
        // applied, so a refusal here writes nothing.
        ApplyProviderEndpoint(agent, request.ProviderEndpointMode, request.ProviderEndpoint, finalKind,
            kindChanged: finalKind != agent.Kind);

        var previousCwd = agent.WorkingDirectory;
        agent.Name = request.Name.Trim();
        agent.Slug = await UniqueSlugAsync(Slugify(request.Name), agent.Id, ct);
        agent.WorkingDirectory = request.WorkingDirectory.Trim();
        agent.Details = request.Details?.Trim() ?? string.Empty;
        agent.DefaultWorkflowTemplateId = request.DefaultWorkflowTemplateId;
        agent.AssignmentPolicy = request.AssignmentPolicy;
        // Every agent keeps a default board (Add-Work and card routing rely on it): null means
        // "leave unchanged" (mirrors AlwaysOn/RemoteControlEnabled) — an update can MOVE the agent
        // to another board, never clear the link. Unconditional assignment here silently orphaned
        // agents whenever an update omitted the board.
        if (request.BoardId is { } newBoardId)
            agent.BoardId = newBoardId;
        if (request.AlwaysOn is { } alwaysOn)
            agent.AlwaysOn = alwaysOn;
        if (request.RemoteControlEnabled is { } remoteControlEnabled)
            agent.RemoteControlEnabled = remoteControlEnabled;
        // GitHub #185: who the agent belongs to for schedule permissions; empty clears it (the instance's own).
        if (request.OwnerLogin is { } ownerLogin)
            agent.OwnerLogin = string.IsNullOrWhiteSpace(ownerLogin) ? null : ownerLogin.Trim()[..Math.Min(ownerLogin.Trim().Length, 200)];
        if (request.SystemPromptAppend is { } systemPromptAppend)
        {
            // CARD-0106 S2: a placeholder here would be resolved into --append-system-prompt, which
            // is an ARGUMENT (process-listing-visible, quoted into failure reasons) whose text also
            // lands in the transcript. Refused at the moment it is typed, not silently stripped —
            // stripping would launch the agent under a contract that quietly lost a line.
            ApiKeyPlaceholderInPromptGuard(systemPromptAppend);
            agent.SystemPromptAppend = string.IsNullOrWhiteSpace(systemPromptAppend) ? null : systemPromptAppend;
        }

        // Null leaves it alone (an older caller must not wipe a configured environment); an empty
        // dictionary is the explicit clear.
        if (request.LaunchEnv is { } launchEnv)
            agent.LaunchEnvJson = AgentLaunchEnv.Serialize(AgentLaunchEnv.Validate(launchEnv));
        if (request.ModelLevel is { } modelLevel)
            agent.ModelLevel = modelLevel;
        if (request.ReplyStyle is { } replyStyle)
            agent.ReplyStyle = replyStyle;
        if (request.SessionBackend is { } sessionBackend)
            agent.SessionBackend = sessionBackend;
        // Applied even when null — null IS the "use the global default" state (CARD-0082 S2).
        agent.AutoCompactEnabled = request.AutoCompactEnabled;
        agent.AutoCompactIdleMinutes = request.AutoCompactIdleMinutes;
        agent.AutoCompactContextPercent = request.AutoCompactContextPercent;
        // CARD-0058 slice 6. Null leaves attachments alone; an empty list detaches everything. The
        // rows change here and nothing else does: the agent's RUNNING session keeps the bundles it
        // launched with, which is what the drift badge on the detail DTO is for.
        if (request.BundleKeys is { } bundleKeys)
            await AgentBundleAttachments.SetAsync(new AgentBundleAttachmentStore(_db), agent, bundleKeys, UtcNow(), ct);
        if (request.TuiProfileId is { } profileId)
        {
            await ApplyTuiSelectionAsync(
                agent,
                profileId,
                request.ModelId,
                profileRequired: true,
                ct);
        }
        // CARD-0139. After TuiProfileId so a PATCH that moves the profile AND asserts Kind is
        // checked against the NEW profile, not the one this request is replacing.
        if (request.Kind is { } requestedKind)
            await ApplyKindAssertOrSetAsync(agent, requestedKind, ct);
        if (request.PolicyRefreshMode is { } policyRefreshMode)
            agent.PolicyRefreshMode = policyRefreshMode;
        if (request.HerdrWorkspaceLabel is not null)
            agent.HerdrWorkspaceLabel = NormalizeHerdrLabel(request.HerdrWorkspaceLabel, nameof(request.HerdrWorkspaceLabel));
        if (request.HerdrTabLabel is not null)
            agent.HerdrTabLabel = NormalizeHerdrLabel(request.HerdrTabLabel, nameof(request.HerdrTabLabel));
        if (request.PinClaudeImportMode is { } pinClaudeImportMode)
            agent.PinClaudeImportMode = pinClaudeImportMode;
        agent.UpdatedAt = UtcNow();

        if (specialistIdentityChanged)
            await _db.StandingSpecialistCandidateStates.Where(c => c.PhysicalAgentId == agent.Id)
                .ExecuteUpdateAsync(u => u.SetProperty(c => c.QualifiedAt, (DateTime?)null)
                    .SetProperty(c => c.Status, c => c.Status == StandingSpecialistCandidateStatus.Quarantined
                        ? StandingSpecialistCandidateStatus.Quarantined : StandingSpecialistCandidateStatus.Unqualified), ct);
        await SaveChangesOrConflictAsync($"Agent '{agent.Name}' was modified by another operation.", ct);
        if (placementTransaction is not null) await placementTransaction.CommitAsync(ct);
        if (_pins is not null
            && !string.Equals(previousCwd, agent.WorkingDirectory, StringComparison.OrdinalIgnoreCase))
            await _pins.OnWorkingDirectoryChangedAsync(agent, previousCwd, ct);
        await _eventBus.PublishToAllAsync("AgentChanged", new AgentChangedEventDto(agent.Id), ct);

        return await WithProviderEndpointWarningsAsync(await GetByIdAsync(agent.Id, ct), agent, ct);
    }

    /// <summary>
    /// Backfill: every standing agent must have a default board; pool delegates are boardless by design
    /// (CARD-0210). Standing agents created before that rule — or whose
    /// board link was cleared by the old update path — are RE-LINKED to their original board when
    /// it still exists (same project, named after the agent, not claimed by another agent);
    /// otherwise a board (and, when needed, project) is created for that standing agent. Runs at
    /// startup; idempotent. Saves per agent so two boardless agents sharing a
    /// working directory reuse one project.
    /// </summary>
    public async Task<int> EnsureAgentBoardsAsync(CancellationToken ct)
    {
        // Work from ids and re-read each agent: this is a global sweep over every boardless agent,
        // and the rows can move under it. One agent that cannot be linked — its project deleted
        // between the resolve and the insert, say — is logged and skipped rather than aborting the
        // backfill for everyone behind it. This runs during startup; failing the whole sweep on one
        // bad row is the worst available outcome.
        var orphanIds = await _db.Agents
            .Where(a => a.BoardId == null && !a.IsPoolDelegate && a.StandingSpecialistRole == null)
            .Select(a => a.Id)
            .ToListAsync(ct);

        var linked = 0;
        foreach (var agentId in orphanIds)
        {
            try
            {
                var agent = await _db.Agents.FirstOrDefaultAsync(a => a.Id == agentId, ct);
                // Deleted, or linked by someone else, since the sweep began.
                if (agent is null || agent.BoardId is not null)
                    continue;

                var now = UtcNow();
                var project = await ResolveProjectForWorkingDirectoryAsync(agent.WorkingDirectory, agent.Name, now, ct);

                var claimedBoardIds = await _db.Agents
                    .Where(a => a.BoardId != null)
                    .Select(a => a.BoardId!.Value)
                    .ToListAsync(ct);
                var adopted = await _db.Boards
                    .Where(b => b.ProjectId == project.Id && b.Name == agent.Name && !claimedBoardIds.Contains(b.Id))
                    .OrderBy(b => b.CreatedAt)
                    .FirstOrDefaultAsync(ct);

                var boardId = adopted?.Id;
                if (boardId is null)
                {
                    var board = BuildAgentBoard(project, await UniqueBoardNameAsync(project.Id, agent.Name, ct), now);
                    _db.Boards.Add(board);
                    boardId = board.Id;
                }

                agent.BoardId = boardId;
                agent.UpdatedAt = now;
                await SaveChangesOrConflictAsync(
                    $"A default board for agent '{agent.Name}' could not be created because another operation changed agent data.",
                    ct);
                linked++;
                await _eventBus.PublishToAllAsync("BoardChanged", new { boardId }, ct);
                await _eventBus.PublishToAllAsync("AgentChanged", new AgentChangedEventDto(agent.Id), ct);
            }
            catch (ConflictException ex)
            {
                // ConflictException now carries the real database error, so this line says which
                // constraint broke instead of "something changed".
                _logger.LogWarning(ex, "Skipped board backfill for agent {AgentId}", agentId);
                // Drop the failed attempt; the next agent re-reads from a clean tracker.
                _db.ChangeTracker.Clear();
            }
        }

        return linked;
    }

    public async Task DeleteAsync(Guid id, CancellationToken ct)
    {
        var agent = await _db.Agents
            .FirstOrDefaultAsync(a => a.Id == id, ct)
            ?? throw new NotFoundException(nameof(Agent), id);
        // CARD-1190: a specialist used to hold the agent row across the session kill. Stop holds
        // the session and then waits for the agent, so that order deadlocks (40P01) when the row
        // is Failed but the runtime is still live. Take session then agent, capture the generation,
        // release both, and kill only that generation. Re-lock in the same order and refuse when
        // the pointer or generation moved before deleting the row.
        DeleteTarget? captured = null;
        var specialist = StandingSpecialistSeatPolicy.IsCheck(agent);
        if (specialist)
        {
            await using var gate = await LockSessionThenOwnerAsync(agent, ct);
            if (await SpecialistDeleteIsBusyAsync(agent, ct))
                throw new ConflictException(
                    "Stop the specialist and let its owned work settle before deleting it.",
                    "specialist_delete_busy");
            captured = await CaptureDeleteTargetAsync(agent, ct);
            await gate.CommitAsync(ct);
        }

        if (specialist && SpecialistDeleteBeforeUnlockedKill is not null)
            await SpecialistDeleteBeforeUnlockedKill(ct);

        await StopLiveSessionBeforeDeleteAsync(agent, captured, ct);

        await using var specialistTransaction = specialist
            ? await LockSessionThenOwnerAsync(agent, ct)
            : (IDbContextTransaction?)null;
        if (specialistTransaction is not null && captured is DeleteTarget locked
            && !await CapturedTargetMatchesAsync(agent, locked, ct))
            throw DeleteGenerationChanged();
        if (specialistTransaction is not null && await SpecialistDeleteIsBusyAsync(agent, ct))
            throw new ConflictException(
                "Stop the specialist and let its owned work settle before deleting it.",
                "specialist_delete_busy");

        // Pipeline runs belong to cards, not to the agent holding a queue position.
        var now = UtcNow();
        var assignedCards = await _db.Cards
            .Where(c => c.AssignedAgentId == id)
            .ToListAsync(ct);
        foreach (var card in assignedCards)
        {
            card.AssignedAgentId = null;
            card.AgentQueuePosition = null;
            card.UpdatedAt = now;
            card.ConcurrencyToken = Guid.NewGuid();
        }

        if (assignedCards.Count > 0)
            await SaveChangesOrConflictAsync($"Agent '{agent.Name}' was modified by another operation.", ct);

        if (_pins is not null)
            await _pins.PreserveCleanupOnDeleteAsync(id, ct);
        _db.Agents.Remove(agent);
        await SaveChangesOrConflictAsync($"Agent '{agent.Name}' was modified by another operation.", ct);
        if (specialistTransaction is not null) await specialistTransaction.CommitAsync(ct);

        await _eventBus.PublishToAllAsync("AgentChanged", new AgentChangedEventDto(id), ct);
        foreach (var card in assignedCards)
            await _eventBus.PublishToAllAsync("CardChanged", new { boardId = card.BoardId, cardId = card.Id }, ct);
    }

    /// <summary>
    /// Session row, then the specialist owner, retrying when the pointer moves so the agent lock
    /// is never held across a lock of a different session. Caller commits or disposes.
    /// </summary>
    private async Task<IDbContextTransaction> LockSessionThenOwnerAsync(Agent agent, CancellationToken ct)
    {
        const int maxAttempts = 3;
        for (var attempt = 1; ; attempt++)
        {
            var transaction = await _db.Database.BeginTransactionAsync(ct);
            var keep = false;
            try
            {
                var pointer = await _db.Agents.AsNoTracking()
                    .Where(a => a.Id == agent.Id)
                    .Select(a => a.PersistentSessionId)
                    .SingleAsync(ct);
                Guid? lockedSession = null;
                if (Guid.TryParse(pointer, out var sessionToLock))
                {
                    await _db.AgentSessions.FromSqlInterpolated(
                        $"""SELECT * FROM "AgentSessions" WHERE "Id" = {sessionToLock} FOR UPDATE""")
                        .AsNoTracking().SingleOrDefaultAsync(ct);
                    lockedSession = sessionToLock;
                }

                var ownerId = agent.StandingSpecialistOwnerId ?? agent.Id;
                await _db.Agents.FromSqlInterpolated(
                    $"""SELECT * FROM "Agents" WHERE "Id" = {ownerId} FOR UPDATE""")
                    .AsNoTracking().SingleOrDefaultAsync(ct);
                await _db.Entry(agent).ReloadAsync(ct);
                if (Guid.TryParse(agent.PersistentSessionId, out var reloadedSession)
                    && reloadedSession != lockedSession)
                {
                    if (attempt == maxAttempts)
                        throw new ConflictException(
                            "The session changed while the delete was taking its locks.",
                            "delete_session_lock_order");
                }
                else
                {
                    keep = true;
                    return transaction;
                }
            }
            finally
            {
                if (!keep)
                    await transaction.DisposeAsync();
            }
        }
    }

    private async Task<bool> SpecialistDeleteIsBusyAsync(Agent agent, CancellationToken ct)
    {
        if (await _db.AgentTasks.AnyAsync(t => t.AgentId == agent.Id && (t.Status == AgentTaskStatus.Queued
            || t.Status == AgentTaskStatus.Dispatched || t.Status == AgentTaskStatus.Working
            || t.Status == AgentTaskStatus.Blocked), ct))
            return true;
        return Guid.TryParse(agent.PersistentSessionId, out var specialistSession)
            && await _db.AgentSessions.AnyAsync(
                s => s.Id == specialistSession && LiveSessionStatuses.Contains(s.Status), ct);
    }

    /// <summary>
    /// CARD-0691 D-5: an agent row is its session's only owner (<c>AgentSession</c> has no FK to it, just
    /// <c>PersistentSessionId</c>), so deleting the row while the session runs leaves a process nothing
    /// will stop. Stop a Starting/Running/Stopping session first as the operator's own request, and
    /// refuse with 409 <c>agent_delete_session_live</c> when it is still live afterwards (the stop
    /// threw, did not take, or no stopper is wired) — the row is kept rather than orphaning it.
    /// </summary>
    private async Task<DeleteTarget?> CaptureDeleteTargetAsync(Agent agent, CancellationToken ct)
    {
        if (!Guid.TryParse(agent.PersistentSessionId, out var sessionId))
            return null;
        var started = await _db.AgentSessions.AsNoTracking()
            .Where(s => s.Id == sessionId)
            .Select(s => (DateTime?)s.StartedAt)
            .SingleOrDefaultAsync(ct);
        return started is DateTime generation ? new DeleteTarget(sessionId, generation) : null;
    }

    /// <summary>
    /// Session then agent, same order as the delete lock. The transaction ends before the caller
    /// kills, so Start can take those locks; the generation on the kill is what keeps the new life safe.
    /// </summary>
    private async Task<bool> CapturedTargetStillHeldAsync(Agent agent, DeleteTarget target, CancellationToken ct)
    {
        await using var tx = await _db.Database.BeginTransactionAsync(ct);
        var session = await _db.AgentSessions.FromSqlInterpolated(
            $"""SELECT * FROM "AgentSessions" WHERE "Id" = {target.SessionId} FOR UPDATE""")
            .AsNoTracking().SingleOrDefaultAsync(ct);
        var ownerId = agent.StandingSpecialistOwnerId ?? agent.Id;
        await _db.Agents.FromSqlInterpolated(
            $"""SELECT * FROM "Agents" WHERE "Id" = {ownerId} FOR UPDATE""")
            .AsNoTracking().SingleOrDefaultAsync(ct);
        var pointer = await _db.Agents.AsNoTracking()
            .Where(a => a.Id == agent.Id)
            .Select(a => a.PersistentSessionId)
            .SingleOrDefaultAsync(ct);
        return session is not null
            && SessionGeneration.Equal(session.StartedAt, target.Generation)
            && Guid.TryParse(pointer, out var sessionId)
            && sessionId == target.SessionId;
    }

    private async Task<bool> CapturedTargetMatchesAsync(Agent agent, DeleteTarget target, CancellationToken ct)
    {
        var started = await _db.AgentSessions.AsNoTracking()
            .Where(s => s.Id == target.SessionId)
            .Select(s => (DateTime?)s.StartedAt)
            .SingleOrDefaultAsync(ct);
        return started is DateTime value
            && SessionGeneration.Equal(value, target.Generation)
            && Guid.TryParse(agent.PersistentSessionId, out var pointer)
            && pointer == target.SessionId;
    }

    private static ConflictException DeleteGenerationChanged() =>
        new("The session generation changed while the delete released its locks. Retry the delete.",
            "specialist_delete_generation_changed");

    private async Task StopLiveSessionBeforeDeleteAsync(Agent agent, DeleteTarget? captured, CancellationToken ct)
    {
        if (captured is DeleteTarget target && !await CapturedTargetStillHeldAsync(agent, target, ct))
            throw DeleteGenerationChanged();

        if (!Guid.TryParse(agent.PersistentSessionId, out var sessionId)
            || await PoolDelegateRelease.IsSessionTerminalAsync(new PoolDelegateReleaseStore(_db), sessionId, _runtime, ct))
            return;

        if (captured is DeleteTarget fence && (sessionId != fence.SessionId))
            throw DeleteGenerationChanged();

        if (_sessions is not null)
        {
            try
            {
                if (captured is DeleteTarget kill)
                    await _sessions.KillGenerationAsync(sessionId, kill.Generation, SessionTerminationSource.OperatorRequest, ct);
                else
                    await _sessions.KillAsync(sessionId, SessionTerminationSource.OperatorRequest, ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogWarning(ex, "Stopping session {SessionId} before deleting agent '{Name}' failed",
                    sessionId, agent.Name);
            }
        }

        if (!await PoolDelegateRelease.IsSessionTerminalAsync(new PoolDelegateReleaseStore(_db), sessionId, _runtime, ct))
            throw new ConflictException(
                $"Agent '{agent.Name}' still has a live session ({sessionId}): it could not be stopped, so the "
                + "agent was not deleted. Stop the session, then delete the agent.",
                "agent_delete_session_live");
    }

    public async Task<AgentDetailDto> AssignCardAsync(Guid id, AssignAgentCardRequest request, CancellationToken ct)
    {
        Guid cardId;
        Guid boardId;
        await using (var transaction = await _db.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct))
        {
            var agent = await LoadAgentForQueueUpdateAsync(id, ct);
            var card = await _db.Cards
                .Include(c => c.Board)
                .FirstOrDefaultAsync(c => c.Id == request.CardId, ct)
                ?? throw new NotFoundException(nameof(Card), request.CardId);

            if (card.AssignedAgentId is not null)
                throw new ConflictException($"Card '{card.Identifier}' is already assigned to an agent.");

            var nextPosition = await _db.Cards
                .Where(c => c.AssignedAgentId == agent.Id && c.AgentQueuePosition != null)
                .MaxAsync(c => (int?)c.AgentQueuePosition, ct) ?? 0;

            var now = UtcNow();
            card.AssignedAgentId = agent.Id;
            card.AgentQueuePosition = nextPosition + 1;
            card.UpdatedAt = now;
            card.ConcurrencyToken = Guid.NewGuid();

            await SaveChangesOrConflictAsync($"Card '{card.Identifier}' was modified by another operation.", ct);
            await transaction.CommitAsync(ct);

            cardId = card.Id;
            boardId = card.BoardId;
        }

        await _eventBus.PublishToAllAsync(
            "AgentQueueChanged",
            new AgentQueueChangedEventDto(id, CardId: cardId, BoardId: boardId),
            ct);
        await _eventBus.PublishToAllAsync("CardChanged", new { boardId, cardId }, ct);

        return await GetByIdAsync(id, ct);
    }

    public async Task<AgentDetailDto> ReorderQueueAsync(Guid id, ReorderAgentQueueRequest request, CancellationToken ct)
    {
        ValidateReorderRequest(request);

        List<Card> changedCards;
        List<Guid> orderedCardIds;
        await using (var transaction = await _db.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct))
        {
            await LoadAgentForQueueUpdateAsync(id, ct);

            var cards = await _db.Cards
                .Where(c => c.AssignedAgentId == id)
                .OrderBy(c => c.AgentQueuePosition)
                .ThenBy(c => c.CreatedAt)
                .ToListAsync(ct);
            var cardsById = cards.ToDictionary(c => c.Id);
            var requestedIds = request.CardIds
                .Where(cardsById.ContainsKey)
                .Distinct()
                .ToList();
            var orderedCards = requestedIds
                .Select(cardId => cardsById[cardId])
                .Concat(cards.Where(c => !requestedIds.Contains(c.Id)))
                .ToList();

            var now = UtcNow();
            changedCards = [];
            for (var index = 0; index < orderedCards.Count; index++)
            {
                var card = orderedCards[index];
                var position = index + 1;
                if (card.AgentQueuePosition == position)
                    continue;

                card.AgentQueuePosition = position;
                card.UpdatedAt = now;
                card.ConcurrencyToken = Guid.NewGuid();
                changedCards.Add(card);
            }

            orderedCardIds = orderedCards.Select(c => c.Id).ToList();
            await SaveChangesOrConflictAsync("Agent queue was modified by another operation.", ct);
            await transaction.CommitAsync(ct);
        }

        await _eventBus.PublishToAllAsync(
            "AgentQueueChanged",
            new AgentQueueChangedEventDto(id, CardIds: orderedCardIds),
            ct);

        foreach (var card in changedCards)
            await _eventBus.PublishToAllAsync("CardChanged", new { boardId = card.BoardId, cardId = card.Id }, ct);

        return await GetByIdAsync(id, ct);
    }

    public async Task RemoveCardAsync(Guid id, Guid cardId, CancellationToken ct)
    {
        Card removedCard;
        List<Card> shiftedCards;
        await using (var transaction = await _db.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct))
        {
            await LoadAgentForQueueUpdateAsync(id, ct);

            removedCard = await _db.Cards
                .FirstOrDefaultAsync(c => c.Id == cardId, ct)
                ?? throw new NotFoundException(nameof(Card), cardId);
            if (removedCard.AssignedAgentId != id)
                throw new ConflictException($"Card '{removedCard.Identifier}' is not assigned to this agent.");

            var now = UtcNow();
            removedCard.AssignedAgentId = null;
            removedCard.AgentQueuePosition = null;
            removedCard.UpdatedAt = now;
            removedCard.ConcurrencyToken = Guid.NewGuid();

            shiftedCards = await CompactQueueAsync(id, cardId, now, ct);
            await SaveChangesOrConflictAsync($"Card '{removedCard.Identifier}' was modified by another operation.", ct);
            await transaction.CommitAsync(ct);
        }

        await _eventBus.PublishToAllAsync(
            "AgentQueueChanged",
            new AgentQueueChangedEventDto(
                id,
                CardId: cardId,
                CardIds: shiftedCards.Select(c => c.Id).ToList(),
                BoardId: removedCard.BoardId),
            ct);
        await _eventBus.PublishToAllAsync(
            "CardChanged",
            new { boardId = removedCard.BoardId, cardId = removedCard.Id },
            ct);
        foreach (var card in shiftedCards)
            await _eventBus.PublishToAllAsync("CardChanged", new { boardId = card.BoardId, cardId = card.Id }, ct);
    }

    private async Task<List<Card>> CompactQueueAsync(Guid agentId, Guid excludedCardId, DateTime now, CancellationToken ct)
    {
        var cards = await _db.Cards
            .Where(c => c.AssignedAgentId == agentId && c.Id != excludedCardId)
            .OrderBy(c => c.AgentQueuePosition)
            .ThenBy(c => c.CreatedAt)
            .ToListAsync(ct);

        var changedCards = new List<Card>();
        for (var index = 0; index < cards.Count; index++)
        {
            var card = cards[index];
            var position = index + 1;
            if (card.AgentQueuePosition == position)
                continue;

            card.AgentQueuePosition = position;
            card.UpdatedAt = now;
            card.ConcurrencyToken = Guid.NewGuid();
            changedCards.Add(card);
        }

        return changedCards;
    }

    private async Task<Agent> LoadAgentForQueueUpdateAsync(Guid id, CancellationToken ct)
    {
        return await _db.Agents
            .FromSqlInterpolated($"""SELECT * FROM "Agents" WHERE "Id" = {id} FOR UPDATE""")
            .FirstOrDefaultAsync(ct)
            ?? throw new NotFoundException(nameof(Agent), id);
    }

    private async Task<Agent> LoadAgentDetailAsync(Guid id, bool asNoTracking, CancellationToken ct)
    {
        var query = _db.Agents
            .Include(a => a.DefaultWorkflowTemplate)
            .Include(a => a.Board)
            .Include(a => a.TuiProfile)!.ThenInclude(p => p!.ActiveRevision)
            .Include(a => a.QueueCards)
                .ThenInclude(c => c.Board)
            .Include(a => a.QueueCards)
                .ThenInclude(c => c.ActiveWorkflowRun)!.ThenInclude(r => r!.CurrentStage)
            .AsSplitQuery();

        if (asNoTracking)
            query = query.AsNoTracking();

        return await query.FirstOrDefaultAsync(a => a.Id == id, ct)
            ?? throw new NotFoundException(nameof(Agent), id);
    }

    private async Task EnsureWorkflowTemplateExistsAsync(Guid? templateId, CancellationToken ct)
    {
        if (templateId is not Guid id)
            return;

        var exists = await _db.WorkflowTemplates.AnyAsync(t => t.Id == id, ct);
        if (!exists)
            throw new NotFoundException(nameof(WorkflowTemplate), id);
    }

    private async Task EnsureBoardExistsAsync(Guid? boardId, CancellationToken ct)
    {
        if (boardId is not Guid id)
            return;

        var exists = await _db.Boards.AnyAsync(b => b.Id == id, ct);
        if (!exists)
            throw new NotFoundException(nameof(Board), id);
    }

    // Reuse an existing project that already points at the same working directory, otherwise create
    // a lightweight internal project for it. The git URL is left blank — an agent's working directory
    // is a local path, and the project exists only to anchor the agent's board.
    private async Task<Project> ResolveProjectForWorkingDirectoryAsync(
        string workingDirectory, string fallbackName, DateTime now, CancellationToken ct)
    {
        var existing = await FindProjectForWorkingDirectoryAsync(workingDirectory, ct);
        if (existing is not null)
            return existing;

        return await CreateProjectForWorkingDirectoryAsync(workingDirectory, fallbackName, now, ct);
    }

    internal async Task<Project?> FindProjectForWorkingDirectoryAsync(string workingDirectory, CancellationToken ct)
    {
        // Project paths may have been stored by a Windows or a Linux host: match them with the
        // host-independent rule shared with project readiness (translatable prefilter in SQL,
        // exact identity on the returned candidates).
        var candidates = await _db.Projects
            .Where(WorkingDirectoryIdentity.CandidateFilter<Project>(p => p.LocalRepositoryPath, workingDirectory))
            .ToListAsync(ct);
        return candidates.FirstOrDefault(p => WorkingDirectoryIdentity.Same(p.LocalRepositoryPath, workingDirectory));
    }

    private async Task<Project> CreateProjectForWorkingDirectoryAsync(
        string workingDirectory, string fallbackName, DateTime now, CancellationToken ct)
    {
        var project = new Project
        {
            Id = Guid.NewGuid(),
            Name = await UniqueProjectNameAsync(DeriveProjectName(workingDirectory, fallbackName), ct),
            GitRepositoryUrl = string.Empty,
            LocalRepositoryPath = workingDirectory,
            BaseBranch = "master",
            ConstitutionPath = "AGENTS.md;CLAUDE.md;README.md",
            CreatedAt = now,
            UpdatedAt = now
        };
        _db.Projects.Add(project);
        return project;
    }

    /// <summary>
    /// True when two stored paths name the same directory. Stored paths come from the Windows
    /// server and from Linux runners, so this uses the spelling-based rule of
    /// <see cref="WorkingDirectoryIdentity"/> and never this host's separator or case rules
    /// (CARD-2070).
    /// </summary>
    internal static bool PathsMatch(string? left, string? right) =>
        WorkingDirectoryIdentity.Same(left, right);

    private static Board BuildAgentBoard(Project project, string name, DateTime now)
    {
        var board = new Board
        {
            Id = Guid.NewGuid(),
            ProjectId = project.Id,
            Project = project,
            Name = name,
            Description = string.Empty,
            TrackerKind = TrackerKind.Internal,
            MaxConcurrentSessions = 1,
            CreatedAt = now,
            UpdatedAt = now
        };
        foreach (var column in BoardService.CreateDefaultColumns(board, now))
            board.Columns.Add(column);
        return board;
    }

    internal static string DeriveProjectName(string workingDirectory, string fallback)
    {
        var trimmed = workingDirectory.TrimEnd('/', '\\');
        var separator = trimmed.LastIndexOfAny(['/', '\\']);
        var leaf = separator >= 0 ? trimmed[(separator + 1)..] : trimmed;
        return string.IsNullOrWhiteSpace(leaf) ? fallback : leaf;
    }

    private async Task<string> UniqueProjectNameAsync(string baseName, CancellationToken ct)
    {
        var name = Cap(baseName);
        var suffix = 2;
        while (await _db.Projects.AnyAsync(p => p.Name == name, ct))
            name = $"{Cap(baseName, suffix)} ({suffix++})";
        return name;
    }

    private async Task<string> UniqueBoardNameAsync(Guid projectId, string baseName, CancellationToken ct)
    {
        var name = Cap(baseName);
        var suffix = 2;
        while (await _db.Boards.AnyAsync(b => b.ProjectId == projectId && b.Name == name, ct))
            name = $"{Cap(baseName, suffix)} ({suffix++})";
        return name;
    }

    // Project/board names are capped at 200 chars in the schema; leave room for the dedupe suffix.
    private static string Cap(string value, int suffix = 0)
    {
        var reserve = suffix == 0 ? 0 : $" ({suffix})".Length;
        var max = 200 - reserve;
        return value.Length <= max ? value : value[..max].TrimEnd();
    }

    private static AgentSummaryDto ToSummaryDto(
        Agent agent, AgentSessionSummaryDto? liveSession, AgentSupervisionDto? supervision,
        bool working = false, PolicyDrift? policyDrift = null)
    {
        policyDrift ??= PolicyDrift.None;
        var (configured, liveSelection) = MapTuiSelection(agent, liveSession);
        return new AgentSummaryDto(
            agent.Id,
            agent.Name,
            agent.Slug,
            agent.WorkingDirectory,
            agent.Details,
            agent.DefaultWorkflowTemplateId,
            agent.DefaultWorkflowTemplate?.Name,
            agent.AssignmentPolicy,
            agent.Status,
            agent.PersistentSessionId,
            agent.CurrentCardId,
            agent.BoardId,
            agent.Board?.Name,
            agent.QueueCards.Count,
            agent.CreatedAt,
            agent.UpdatedAt,
            liveSession,
            agent.AlwaysOn,
            agent.RemoteControlEnabled,
            supervision,
            agent.SystemPromptAppend,
            agent.ModelLevel,
            working,
            agent.TuiProfileId,
            agent.ModelId,
            configured,
            liveSelection,
            agent.ReplyStyle,
            agent.SessionBackend,
            policyDrift.Bundles.Count > 0,
            agent.AutoCompactEnabled,
            agent.AutoCompactIdleMinutes,
            agent.AutoCompactContextPercent,
            AgentLaunchEnv.Parse(agent.LaunchEnvJson),
            agent.Kind,
            policyDrift,
            agent.HerdrWorkspaceLabel,
            agent.HerdrTabLabel,
            agent.StandingSpecialistOwnerId);
    }

    private async Task<Dictionary<Guid, DateTime>> LoadLastRefreshedAtAsync(
        IEnumerable<Guid> agentIds, CancellationToken ct)
    {
        var ids = agentIds.Distinct().ToList();
        if (ids.Count == 0)
            return [];

        return await _db.AgentIncidents.AsNoTracking()
            .Where(i => i.AgentId != null
                && ids.Contains(i.AgentId.Value)
                && i.Kind == AgentIncidentKind.PolicyRefreshed)
            .GroupBy(i => i.AgentId!.Value)
            .Select(g => new { g.Key, At = g.Max(i => i.CreatedAt) })
            .ToDictionaryAsync(x => x.Key, x => x.At, ct);
    }

    private AgentDetailDto ToDetailDto(
        Agent agent, AgentSessionSummaryDto? liveSession, AgentSupervisionDto? supervision = null,
        bool working = false, LiveSession? live = null, IReadOnlyList<string>? attachedKeys = null,
        DateTime? lastRefreshedAt = null)
    {
        var queue = agent.QueueCards
            .Where(c => c.AgentQueuePosition is not null)
            .OrderBy(c => c.AgentQueuePosition)
            .ThenBy(c => c.CreatedAt)
            .Select(c => new AgentQueueCardDto(
                c.Id,
                c.BoardId,
                c.Board.Name,
                c.Identifier,
                c.Title,
                c.Importance,
                c.Urgency,
                c.AgentQueuePosition!.Value,
                c.ActiveWorkflowRunId,
                c.ActiveWorkflowRun?.Status,
                c.ActiveWorkflowRun?.CurrentStage?.Name))
            .ToList();
        var (configured, liveSelection) = MapTuiSelection(agent, liveSession);
        var keys = attachedKeys ?? [];
        var composed = Compose(agent, keys);
        var drift = DriftOf(agent, live, composed, lastRefreshedAt);

        return new AgentDetailDto(
            agent.Id,
            agent.Name,
            agent.Slug,
            agent.WorkingDirectory,
            agent.Details,
            agent.DefaultWorkflowTemplateId,
            agent.DefaultWorkflowTemplate?.Name,
            agent.AssignmentPolicy,
            agent.Status,
            agent.PersistentSessionId,
            agent.CurrentCardId,
            agent.BoardId,
            agent.Board?.Name,
            queue,
            agent.CreatedAt,
            agent.UpdatedAt,
            liveSession,
            agent.AlwaysOn,
            agent.RemoteControlEnabled,
            supervision,
            agent.SystemPromptAppend,
            agent.ModelLevel,
            working,
            agent.TuiProfileId,
            agent.ModelId,
            configured,
            liveSelection,
            agent.ReplyStyle,
            agent.SessionBackend,
            // What the NEXT launch will carry, composed the same way AgentControlService composes it
            // — recomputed per request rather than stored, so the list can never drift from the repo.
            composed.Stamps,
            drift.Bundles.Count > 0,
            keys,
            agent.AutoCompactEnabled,
            agent.AutoCompactIdleMinutes,
            agent.AutoCompactContextPercent,
            AgentLaunchEnv.Parse(agent.LaunchEnvJson),
            agent.Kind,
            drift,
            agent.HerdrWorkspaceLabel,
            agent.HerdrTabLabel,
            agent.StandingSpecialistOwnerId,
            agent.PinClaudeImportMode)
        {
            // CARD-0167 S2. What the operator wrote: a URL and a key NAME, never a resolved value.
            ProviderEndpointMode = agent.ProviderEndpointMode,
            ProviderEndpoint = agent.ProviderEndpointMode == ProviderEndpointMode.Endpoint
                ? ProviderEndpointSettings.Parse(agent.ProviderEndpointJson)
                : null,
            OwnerLogin = agent.OwnerLogin,
        };
    }

    /// <summary>
    /// CARD-0167 S2. Applies a create/PATCH's provider endpoint fields to the row, validated
    /// against <paramref name="finalKind"/>. Both null leaves the row alone, except that a kind
    /// change re-checks a stored Endpoint-mode endpoint (a Claude endpoint without a key name is
    /// not a valid Codex one, and the PATCH that moved the kind is where to hear that).
    /// </summary>
    private static void ApplyProviderEndpoint(
        Agent agent,
        ProviderEndpointMode? requestedMode,
        ProviderEndpointDto? requestedEndpoint,
        AgentKind finalKind,
        bool kindChanged)
    {
        if (requestedMode is null && requestedEndpoint is null)
        {
            if (kindChanged && agent.ProviderEndpointMode == ProviderEndpointMode.Endpoint)
                ProviderEndpointSettings.Validate(ProviderEndpointSettings.Parse(agent.ProviderEndpointJson), finalKind, "providerEndpoint");
            return;
        }

        var mode = requestedMode ?? agent.ProviderEndpointMode;
        if (!Enum.IsDefined(mode))
            throw new ValidationException("providerEndpointMode", "providerEndpointMode must be Inherit, Endpoint or Direct.");
        if (mode != ProviderEndpointMode.Endpoint)
        {
            if (requestedEndpoint is not null)
            {
                throw new ValidationException(
                    "providerEndpoint",
                    $"An agent in {mode} mode has no endpoint of its own; set providerEndpointMode to Endpoint or omit providerEndpoint.",
                    ProviderEndpointSettings.NotApplicableCode);
            }
            agent.ProviderEndpointMode = mode;
            agent.ProviderEndpointJson = null;
            return;
        }

        var endpoint = requestedEndpoint ?? ProviderEndpointSettings.Parse(agent.ProviderEndpointJson);
        var validated = ProviderEndpointSettings.Validate(endpoint, finalKind, "providerEndpoint");
        agent.ProviderEndpointMode = ProviderEndpointMode.Endpoint;
        agent.ProviderEndpointJson = ProviderEndpointSettings.Serialize(validated);
    }

    /// <summary>
    /// CARD-0167 D-8: after a save, name (never resolve) an Endpoint-mode key that exists at neither
    /// the agent's project scope (via its board) nor global scope.
    /// </summary>
    private async Task<AgentDetailDto> WithProviderEndpointWarningsAsync(AgentDetailDto dto, Agent agent, CancellationToken ct)
    {
        var endpoint = agent.ProviderEndpointMode == ProviderEndpointMode.Endpoint
            ? ProviderEndpointSettings.Parse(agent.ProviderEndpointJson)
            : null;
        if (endpoint is null || endpoint.ApiKeyName is null)
            return dto;

        Guid? projectId = agent.BoardId is { } boardId
            ? await _db.Boards.AsNoTracking().Where(b => b.Id == boardId).Select(b => (Guid?)b.ProjectId).FirstOrDefaultAsync(ct)
            : null;
        var warnings = await ProviderEndpointSettings.MissingKeyWarningsAsync(
            new ProviderEndpointSettingsStore(_db),
            projectId,
            new Dictionary<string, ProviderEndpointDto>(StringComparer.Ordinal) { [agent.Kind.ToString()] = endpoint },
            ct);
        return warnings.Count == 0 ? dto : dto with { Warnings = [.. dto.Warnings, .. warnings] };
    }

    private static (AgentTuiConfiguredSelectionDto? Configured, AgentTuiLiveSessionSelectionDto? Live)
        MapTuiSelection(Agent agent, AgentSessionSummaryDto? liveSession)
    {
        var configured = agent.TuiProfileId is null
            ? null
            : new AgentTuiConfiguredSelectionDto(
                agent.TuiProfileId,
                agent.ModelId,
                agent.TuiProfile?.DisplayName,
                agent.TuiProfile?.ActiveRevision?.RevisionNumber);

        if (liveSession is null)
            return (configured, null);

        var pendingRestart =
            liveSession.TuiProfileRevisionId != agent.TuiProfile?.ActiveRevisionId
            || !string.Equals(
                liveSession.EffectiveModelId,
                agent.ModelId,
                StringComparison.Ordinal);

        var liveSelection = new AgentTuiLiveSessionSelectionDto(
            liveSession.TuiProfileRevisionId,
            liveSession.EffectiveModelId,
            pendingRestart);
        return (configured, liveSelection);
    }

    private async Task ApplyTuiSelectionAsync(
        Agent agent,
        Guid? requestedProfileId,
        string? requestedModelId,
        bool profileRequired,
        CancellationToken ct)
    {
        AgentTuiProfile? profile;
        if (requestedProfileId is { } profileId)
        {
            profile = await _db.AgentTuiProfiles
                .Include(candidate => candidate.ActiveRevision)
                .Include(candidate => candidate.Models)
                .SingleOrDefaultAsync(candidate => candidate.Id == profileId, ct)
                ?? throw new NotFoundException(nameof(AgentTuiProfile), profileId);
        }
        else if (!profileRequired)
        {
            profile = await _db.AgentTuiProfiles
                .Include(candidate => candidate.ActiveRevision)
                .Include(candidate => candidate.Models)
                .SingleOrDefaultAsync(candidate => candidate.IsDefault, ct);
            if (profile is null)
            {
                agent.TuiProfileId = null;
                agent.ModelId = NormalizeModelId(requestedModelId);
                // D1 second half: a row with no profile keeps its own Kind. A pool delegate's
                // Kind is the only fact protecting it from being claimed by the wrong task kind.
                return;
            }
        }
        else
        {
            return;
        }

        if (!profile.IsEnabled)
        {
            throw new ConflictException(
                "The selected runner profile is disabled.",
                "profile_disabled");
        }
        if (profile.ActiveRevisionId is null)
        {
            throw new ConflictException(
                "The selected runner profile has no active revision.",
                "profile_not_validated");
        }

        var modelId = NormalizeModelId(requestedModelId);
        if (modelId is not null)
        {
            // CARD-0182 D3: an exact model on a profile that passes no model argument is a
            // contradiction the operator wrote. Refuse it here (and again at launch) rather than
            // silently dropping it or passing it under a default --model the profile never declared.
            if (string.IsNullOrWhiteSpace(profile.ActiveRevision?.ModelArgumentName))
            {
                throw new ConflictException(
                    "The selected runner profile passes no model argument; clear the exact model or set the profile's model argument name.",
                    "model_argument_unsupported");
            }

            EnsureModelInProfile(profile, modelId);
        }

        agent.TuiProfileId = profile.Id;
        agent.ModelId = modelId;
        AgentProfileKind.Sync(agent, profile);
    }

    /// <summary>
    /// CARD-0139 assert-or-set. A pool delegate's Kind is owned by the dispatcher and is refused
    /// even when the requested value agrees. A profiled agent's Kind is derived from the attached
    /// profile (CARD-0138 D1): agreement is a no-op, disagreement is 409. Only a non-pool agent
    /// with no profile at all takes the write.
    /// </summary>
    private async Task ApplyKindAssertOrSetAsync(Agent agent, AgentKind requestedKind, CancellationToken ct)
    {
        if (agent.IsPoolDelegate)
        {
            throw new ConflictException(
                $"Agent '{agent.Name}' is a pool delegate; its Kind is owned by the task dispatcher and cannot be set. Omit kind.",
                "agent_kind_pool_delegate");
        }

        if (agent.TuiProfileId is { } profileId)
        {
            var profile = await _db.AgentTuiProfiles
                .AsNoTracking()
                .Where(p => p.Id == profileId)
                .Select(p => new { p.DisplayName, p.Kind })
                .SingleOrDefaultAsync(ct)
                ?? throw new NotFoundException(nameof(AgentTuiProfile), profileId);

            if (requestedKind == profile.Kind)
                return;

            throw new ConflictException(
                $"Agent '{agent.Name}' runs the '{profile.DisplayName}' runner profile ({profile.Kind}); its Kind cannot be set to {requestedKind}. Change the agent's runner profile instead, or omit kind.",
                "agent_kind_profile_mismatch");
        }

        agent.Kind = requestedKind;
    }

    private static string? NormalizeModelId(string? modelId) =>
        string.IsNullOrWhiteSpace(modelId) ? null : modelId.Trim();

    private void EnsureModelInProfile(AgentTuiProfile profile, string modelId)
    {
        if (profile.Models.Any(model =>
                string.Equals(model.Identifier, modelId, StringComparison.Ordinal)))
        {
            return;
        }

        // Curated suggestions are valid exact selections even before discovery persists them.
        // Keep this aligned with AgentTuiLaunchResolver.
        var curated = new AgentTuiRunnerCatalog()
            .Get(profile.Kind)
            .CuratedModels
            .Any(model => string.Equals(model.Identifier, modelId, StringComparison.Ordinal));
        if (curated)
            return;

        throw new ConflictException(
            "The selected model is not part of the profile catalogue.",
            "model_not_in_profile");
    }

    private async Task<string> UniqueSlugAsync(string baseSlug, Guid? excludeAgentId, CancellationToken ct)
    {
        var slug = TrimSlug(baseSlug);
        var suffix = 2;
        while (await _db.Agents.AnyAsync(a => a.Slug == slug && a.Id != excludeAgentId, ct))
        {
            var suffixText = $"-{suffix++}";
            slug = $"{TrimSlug(baseSlug, 120 - suffixText.Length)}{suffixText}";
        }

        return slug;
    }

    private static string Slugify(string name)
    {
        var chars = name.Trim().ToLowerInvariant()
            .Select(ch => char.IsLetterOrDigit(ch) ? ch : '-')
            .ToArray();
        var slug = string.Join('-', new string(chars).Split('-', StringSplitOptions.RemoveEmptyEntries));
        return string.IsNullOrWhiteSpace(slug) ? $"agent-{Guid.NewGuid():N}" : slug;
    }

    private static string TrimSlug(string slug, int maxLength = 120)
    {
        if (slug.Length <= maxLength)
            return slug;

        return slug[..maxLength].Trim('-');
    }

    /// <summary>
    /// CARD-0106 S2 — placeholders are legal in environment VALUES only. System-prompt text becomes
    /// a launch ARGUMENT and lands in the transcript, so a key resolved into one would be a key
    /// published. Refused as a 422 the operator sees, ahead of the launch tripwire that would
    /// otherwise catch it much later and only when they tried to start the agent.
    /// </summary>
    private static void ApiKeyPlaceholderInPromptGuard(string? systemPromptAppend)
    {
        if (!ApiKeyPlaceholder.ContainsMarker(systemPromptAppend))
            return;

        throw new ValidationException(
            "systemPromptAppend",
            "An API key placeholder is not supported in system-prompt text: it becomes a launch "
            + "argument, which is visible to any process lister and is written into the agent's "
            + "transcript. Put the placeholder in the agent's launch environment instead.");
    }

    private static void ValidateAgentRequest(string name, string workingDirectory)
    {
        var errors = new Dictionary<string, string[]>();
        if (string.IsNullOrWhiteSpace(name))
            errors["Name"] = ["Agent name is required."];
        if (string.IsNullOrWhiteSpace(workingDirectory))
            errors["WorkingDirectory"] = ["Working directory is required."];

        if (errors.Count > 0)
            throw new ValidationException(errors);
    }

    private static void ValidateAutoCompactOverrides(int? idleMinutes, int? contextPercent)
    {
        var errors = new Dictionary<string, string[]>();
        if (idleMinutes is <= 0)
            errors["AutoCompactIdleMinutes"] = ["Must be a positive number of minutes, or empty to use the default."];
        if (contextPercent is < 1 or > 100)
            errors["AutoCompactContextPercent"] = ["Must be between 1 and 100, or empty to use the default."];
        if (errors.Count > 0)
            throw new ValidationException(errors);
    }

    private static void ValidateReorderRequest(ReorderAgentQueueRequest request)
    {
        if (request.CardIds is null)
            throw new ValidationException(nameof(request.CardIds), "Card ids are required.");
    }

    /// <summary>
    /// Turns a failed save into a 409. Both the inner exception and a log line are kept: this used
    /// to swallow the exception whole and report every failure as "another operation changed agent
    /// data", which is only true for a genuine concurrency conflict. A unique-index violation from
    /// the check-then-insert in <see cref="UniqueSlugAsync"/> reported the same sentence, so an
    /// intermittent test failure looked like a race on the row it had just created rather than a
    /// collision on a name.
    /// </summary>
    private async Task SaveChangesOrConflictAsync(string message, CancellationToken ct)
    {
        try
        {
            await _db.SaveChangesAsync(ct);
        }
        catch (DbUpdateConcurrencyException ex)
        {
            throw ConflictFrom(message, ex);
        }
        catch (DbUpdateException ex)
        {
            throw ConflictFrom(message, ex);
        }
    }

    /// <summary>
    /// CARD-0160 / CARD-0187: Herdr is spiked for ClaudeCode, Grok, and Codex. OpenCode/Raw (and
    /// any future unmapped kind) are refused by name. AlwaysOn and channel-bound refusals were
    /// lifted (CARD-0186). Refusal, never silent remap.
    /// </summary>
    internal static string? NormalizeHerdrLabel(string? value, string field)
    {
        if (string.IsNullOrWhiteSpace(value))
            return null;

        var trimmed = value.Trim();
        if (trimmed.Length > Agent.HerdrLabelMaxLength)
        {
            throw new ValidationException(
                field,
                $"Must be at most {Agent.HerdrLabelMaxLength} characters.");
        }

        if (trimmed.Any(char.IsControl))
            throw new ValidationException(field, "Must not contain control characters.");

        return trimmed;
    }

    /// <summary>
    /// Resolves the Kind the Update request would leave on the agent, without mutating it — used
    /// by the CARD-0160 refusal gate so a Kind change in the same PATCH is checked against Herdr.
    /// </summary>
    private async Task<AgentKind> ResolveFinalKindAsync(
        Agent agent, UpdateAgentRequest request, CancellationToken ct)
    {
        if (request.TuiProfileId is { } profileId)
        {
            var profile = await _db.AgentTuiProfiles.AsNoTracking()
                .FirstOrDefaultAsync(p => p.Id == profileId, ct);
            if (profile is not null)
                return profile.Kind;
        }

        if (request.Kind is { } requestedKind)
            return requestedKind;

        return agent.Kind;
    }

    /// <summary>
    /// Builds the 409 for a failed save, logging the real error and keeping it attached.
    /// A genuine concurrency conflict keeps the caller's wording; anything else appends what the
    /// database actually said, because the two are not the same failure and used to be reported
    /// identically.
    /// </summary>
    private ConflictException ConflictFrom(string message, DbUpdateException ex)
    {
        if (ex is DbUpdateConcurrencyException)
        {
            _logger.LogWarning(ex, "Concurrency conflict saving agent data: {Message}", message);
            return new ConflictException(message, ex);
        }

        var detail = DescribeDbFailure(ex);
        _logger.LogWarning(ex, "Save failed changing agent data ({Detail}): {Message}", detail, message);
        return new ConflictException($"{message} ({detail})", ex);
    }

    /// <summary>
    /// True when the save failed because a name this service generates was taken between the
    /// "is it free?" check and the insert — the only failure worth retrying, since retrying
    /// re-derives the name. Enumerated deliberately: retrying any other duplicate would loop on a
    /// collision the retry cannot resolve.
    /// </summary>
    private static bool IsGeneratedNameCollision(DbUpdateException ex) =>
        ex.InnerException is PostgresException
        {
            SqlState: PostgresErrorCodes.UniqueViolation,
            ConstraintName: "IX_Agents_Slug" or "IX_Boards_ProjectId_Name" or "IX_Projects_Name"
        };

    /// <summary>
    /// Names the actual database failure so a 409 says which constraint broke rather than
    /// paraphrasing. Falls back to the innermost exception message for non-Postgres providers.
    /// </summary>
    internal static string DescribeDbFailure(DbUpdateException ex)
    {
        if (ex.InnerException is PostgresException pg)
        {
            var constraint = string.IsNullOrEmpty(pg.ConstraintName) ? pg.TableName : pg.ConstraintName;
            var kind = pg.SqlState switch
            {
                PostgresErrorCodes.UniqueViolation => "duplicate value",
                PostgresErrorCodes.ForeignKeyViolation => "referenced row missing or still referenced",
                PostgresErrorCodes.NotNullViolation => "required value missing",
                PostgresErrorCodes.CheckViolation => "check constraint failed",
                PostgresErrorCodes.SerializationFailure => "serialization failure",
                PostgresErrorCodes.DeadlockDetected => "deadlock",
                _ => $"database error {pg.SqlState}"
            };
            return string.IsNullOrEmpty(constraint) ? kind : $"{kind} on {constraint}";
        }

        var innermost = ex.GetBaseException();
        return innermost.Message;
    }

    private DateTime UtcNow() => _timeProvider.GetUtcNow().UtcDateTime;

    private void RefuseRunnerClaudeRemoteControl(string? runnerId, AgentKind kind, bool enabled)
    {
        if (enabled && kind == AgentKind.ClaudeCode && _phoneHome?.IsRunnerBound(runnerId) == true)
            throw new ConflictException("Remote control is refused for runner-bound Claude Code.",
                "phone_home_remote_control_refused");
    }

    /// <summary>
    /// Bindings for the generated CLAUDE.md channel section (CARD-0250). Empty at create almost
    /// always; Start is the reconcile point because bindings change without relaunch.
    /// </summary>
    private async Task<IReadOnlyList<(string Provider, string Title)>> LoadBoundChannelsAsync(
        Guid agentId, CancellationToken ct)
    {
        var rows = await _db.ChatChannels.AsNoTracking()
            .Where(c => c.AgentId == agentId)
            .OrderBy(c => c.Provider).ThenBy(c => c.Title)
            .Select(c => new { c.Provider, Title = c.Title ?? c.ExternalId })
            .ToListAsync(ct);
        return rows.Select(c => (c.Provider, c.Title)).ToList();
    }
}
