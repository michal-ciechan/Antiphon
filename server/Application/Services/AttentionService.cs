using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Server.Infrastructure.Agents;
using Antiphon.Server.Infrastructure.Agents.SessionRunner;
using Antiphon.SessionRunner.Contracts;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Antiphon.Server.Application.Services;

/// <summary>
/// The fleet-global projection behind <c>GET /api/attention</c> (CARD-0035 slice 1): work that needs
/// a human, each row naming the condition that put it there and the evidence for it.
///
/// <para><b>What keeps it worth opening is the non-membership rule.</b> A session that is mid-turn
/// with a live transcript is never listed for being slow — <see cref="AttentionKind.PastExpectedIdle"/>
/// gates on the SHARED working verdict (<c>SessionMessageQueueService.IsWorkingAsync</c>, not a
/// second implementation of it: three already run in lockstep and a fourth would be a defect). The
/// list is empty on a healthy day by construction, and a diagnostic list that cries wolf is worse
/// than no list, because the one real row arrives among nine false ones.</para>
///
/// <para><b>Read-only, and degrading rather than failing.</b> Every query is <c>AsNoTracking</c>;
/// nothing here writes, kills, retries or settles — every verb in the view is a human click against
/// an endpoint that already exists. A runner that cannot answer costs the caller the runner-derived
/// condition and nothing else: <see cref="AttentionDto.RunnerConsulted"/> goes false and the
/// DB-derived rows are returned exactly as they were.</para>
///
/// <para><b>One row per piece of work.</b> The task-scoped conditions are evaluated in priority
/// order and the first match wins, so a task whose session died before writing anything appears once
/// as <see cref="AttentionKind.DeadSession"/> rather than twice. The order is most-explanatory
/// first: the row a human reads should name the cause, not a downstream symptom of it.</para>
/// </summary>
public sealed partial class AttentionService
{
    /// <summary>
    /// How far back the two recency-windowed conditions look. Fixed rather than configurable in v1
    /// (CARD-0035 §5): there is no ack model, so recency IS the lifecycle for conditions that never
    /// self-clear, and one number nobody has asked to tune does not need a settings class.
    /// </summary>
    private static readonly TimeSpan RecencyWindow = TimeSpan.FromHours(24);

    /// <summary>
    /// Grace before a dispatched task with a silent session counts as never started. The dispatcher's
    /// own watchdog fails it outright at <c>DeliveryFailTimeoutMinutes</c> (10 by default); this
    /// surfaces the same predicate INSIDE that window, so the operator sees it while it is still
    /// recoverable instead of reading about it afterwards in the failure list.
    /// </summary>
    private static readonly TimeSpan NeverStartedGrace = TimeSpan.FromMinutes(2);

    /// <summary>CARD-0547 D-5: an obligation younger than this is an ordinary settlement in flight.</summary>
    private static readonly TimeSpan CommitRecoveryVisibleAfter = TimeSpan.FromMinutes(2);

    /// <summary>
    /// Boot and the <c>WhenIdle</c> launch queue need a moment to persist the UI-origin prompt
    /// row. Fixed, not a setting: CARD-0287 is a read-time Warning, not a tunable watchdog.
    /// </summary>
    private static readonly TimeSpan CardlessDetailsPromptGrace = TimeSpan.FromMinutes(2);

    /// <summary>
    /// How long a live non-AlwaysOn agent may sit idle with no open task before it is a leftover
    /// (CARD-0239 arm 1). Matches <c>ContextCompactionSettings.IdleMinutes</c>'s default (480 = 8 h)
    /// as justification only — not read live, so dropping compaction's idle window cannot flood
    /// this projection. Idle auto-compaction can refresh the transcript clock (delay, not
    /// suppression): it fires only at ≥ 50 % fullness with a 24 h cooldown.
    /// </summary>
    private static readonly TimeSpan AgentLiveIdleThreshold = TimeSpan.FromHours(8);

    /// <summary>
    /// How long a leftover one-off identity (worktree cwd, or sole agent on a same-named
    /// zero-card board) may sit untouched before it is flagged (CARD-0239 arm 2). A PATCH
    /// resets the clock: a touched row is a watched row.
    /// </summary>
    private static readonly TimeSpan AgentLeftoverThreshold = TimeSpan.FromDays(2);

    /// <summary>
    /// The delivery watchdog's own clock, read from delegation settings so this projection and the
    /// sweep cannot disagree about when a brief is overdue for typing (CARD-0117 S5) or when a
    /// caller-session note is overdue for delivery (CARD-0267).
    /// </summary>
    private TimeSpan DeliveryFailTimeout =>
        TimeSpan.FromMinutes(Math.Max(0, _delegation.DeliveryFailTimeoutMinutes));

    /// <summary>
    /// The absolute floor added to the caller's estimate before "past expected" means anything.
    /// Without it the condition is just <c>2 x expected</c>, which on the live database would have
    /// flagged 25 of 67 successful delegations at some point in their run; with it, 11 — and the
    /// idle gate then removes the ones that were merely working hard (measured 2026-08-17).
    /// </summary>
    private static readonly TimeSpan PastExpectedFloor = TimeSpan.FromMinutes(30);

    /// <summary>Failures are context, not an alarm — a bounded tail, newest first.</summary>
    private const int RecentFailureCap = 20;

    /// <summary>
    /// CARD-1085: how many newest records a grouped evidence tail includes before the
    /// "{n} more" segment. Recent incidents take this many per agent and kind. A mixed
    /// historical land row takes this many events that are not that task's representative.
    /// Each record is <see cref="Excerpt"/> of its message or detail: line endings become
    /// LF, the text is trimmed, and a value longer than <see cref="EvidenceChars"/> (400)
    /// keeps the first 400 characters plus an ellipsis. Internal LF stays. The excerpts are
    /// joined with LF. Joining no excerpts, or one empty excerpt, produces an empty string.
    /// Joining two empty excerpts produces one LF. Joining three empty excerpts produces two
    /// LFs (<c>\n\n</c>). When hidden records remain, an empty join is replaced by
    /// "{hidden} more"; any other join is kept and "{hidden} more" is appended after one more
    /// LF. With one hidden record those tails are <c>1 more</c>, <c>1 more</c>,
    /// <c>\n\n1 more</c>, and <c>\n\n\n1 more</c> for 0, 1, 2, and 3 empty excerpts. Both
    /// call sites take at most this many and set hidden to the remainder, so a positive
    /// hidden count has joined three excerpts. Three empty excerpts and one hidden record
    /// therefore produce the tail <c>\n\n\n1 more</c>. A historical row then prefixes the
    /// receipts sentence and one LF when that tail is non-empty; incident evidence is the
    /// tail itself. The cap counts records. It does not count LF-separated segments inside
    /// one excerpt, and this file does not define a physical line.
    /// </summary>
    private const int RecentIncidentVisibleLines = 3;

    private static readonly AgentTaskEventType[] HistoricalReceiptEventTypes =
    [
        AgentTaskEventType.Landed,
        AgentTaskEventType.AlreadyPresent,
        AgentTaskEventType.LandedWithResidue,
        AgentTaskEventType.LandingCleanup,
    ];

    private const int EvidenceChars = 400;
    private const int CheckDigestTailLines = 6;

    /// <summary>
    /// The one runner status this projection acts on. The runner's vocabulary is its own (a string,
    /// not our <see cref="SessionStatus"/>), and "Running" is the only value that can contradict a
    /// settled database row — an "Exited" runner session next to a DB row that says Stopped is two
    /// systems AGREEING, which is not news.
    /// </summary>
    private const string RunnerRunningStatus = "Running";

    /// <summary>The DB verdicts a live runner session contradicts.</summary>
    private static bool IsSettled(SessionStatus status) =>
        status is SessionStatus.Stopped or SessionStatus.Failed;

    private readonly AppDbContext _db;
    // CARD-1729 Phase 9: the partials' reads. DI supplies the scoped store (same context); a harness that predates it
    // gets one over the context it passed.
    private readonly IAttentionStore _store;
    private readonly ISessionRunnerClient _runnerClient;
    private readonly SupervisionSettings _supervision;
    private readonly DelegationSettings _delegation;
    private readonly TimeProvider _timeProvider;
    private readonly ILogger<AttentionService> _logger;
    private readonly IWorkspaceProgressProbe? _workspaceProgress;
    // CARD-0040 S3: only StaleAfterDays is read here. Optional for the same reason
    // _workspaceProgress is — every harness that predates this card keeps constructing this
    // service unchanged; production registers the options section, so DI always supplies it.
    private readonly CardWorkTransitionSettings _cardTransitions;
    private readonly ScheduleSettings _schedules;
    private readonly ZombieCensusState? _censusState;
    private readonly ISessionRunnerDirectory? _runnerDirectory;
    private readonly RunnerAlarmState? _alarms;
    private readonly SeatOccupancyState? _seats;
    private readonly AttentionSettings _attention;
    private readonly TaskProviderWaitReader? _providerWait;
    // CARD-1677 S3: optional so every harness that predates the disk alarm constructs this unchanged.
    private readonly HostStatsCache? _hostStats;
    private readonly WorkspaceDiskAlarmSettings _workspaceDiskAlarm;
    private readonly HostIoWaitAttentionState? _hostIoWaitAttention;
    private readonly IConfiguration? _configuration;
    // CARD-1467: optional. Absent, a land attention row still says "no progress".
    private readonly LandVerificationWaits? _landWaits;
    private readonly IHerdrLane _herdr;

    public AttentionService(
        AppDbContext db,
        IAttentionStore store,
        ISessionRunnerClient runnerClient,
        IOptions<SupervisionSettings> supervision,
        // The deadlines are READ from delegation settings, never restated here (CARD-0020 S2/S3) —
        // the same contract the parked-message row already has with MaxDeliveryAttempts, so this
        // view and the sweep that fails the task can never disagree about when a task is overdue.
        IOptions<DelegationSettings> delegation,
        TimeProvider timeProvider,
        ILogger<AttentionService> logger,
        IWorkspaceProgressProbe? workspaceProgress = null,
        IOptions<CardWorkTransitionSettings>? cardTransitions = null,
        IOptions<ScheduleSettings>? schedules = null,
        ZombieCensusState? censusState = null,
        ISessionRunnerDirectory? runnerDirectory = null,
        RunnerAlarmState? alarms = null,
        SeatOccupancyState? seats = null,
        IOptions<AttentionSettings>? attention = null, TaskProviderWaitReader? providerWait = null,
        HostStatsCache? hostStats = null,
        IOptions<WorkspaceDiskAlarmSettings>? workspaceDiskAlarm = null,
        IConfiguration? configuration = null,
        LandVerificationWaits? landWaits = null,
        IHerdrLane? herdrLane = null,
        HostIoWaitAttentionState? hostIoWaitAttention = null)
    {
        _landWaits = landWaits;
        _herdr = herdrLane ?? HerdrLane.PolicyOnly;
        _hostStats = hostStats;
        _workspaceDiskAlarm = workspaceDiskAlarm?.Value ?? new WorkspaceDiskAlarmSettings();
        _hostIoWaitAttention = hostIoWaitAttention;
        _configuration = configuration;
        _providerWait = providerWait;
        _db = db;
        _store = store;
        _runnerClient = runnerClient;
        _supervision = supervision.Value;
        _delegation = delegation.Value;
        _timeProvider = timeProvider;
        _logger = logger;
        _workspaceProgress = workspaceProgress;
        _cardTransitions = cardTransitions?.Value ?? new CardWorkTransitionSettings();
        _schedules = schedules?.Value ?? new ScheduleSettings();
        _censusState = censusState;
        _runnerDirectory = runnerDirectory;
        _alarms = alarms;
        _seats = seats;
        _attention = attention?.Value ?? new AttentionSettings();
    }

    public async Task<AttentionDto> GetAsync(
        CancellationToken ct, bool includeProgressProbe = true, AlertSeverity? minSeverity = null,
        int parkedSkip = 0, int parkedLimit = SessionMessageQueueService.PendingNotePageDefault)
    {
        var now = _timeProvider.GetUtcNow().UtcDateTime;
        var since = now - RecencyWindow;

        var items = new List<AttentionItemDto>();

        // Incidents consumed as a row's own evidence are struck off the recent-incident sweep, so
        // the same fact is never reported twice under two names.
        var attachedIncidents = new HashSet<Guid>();

        var open = await _db.AgentTasks.AsNoTracking()
            .Where(t => t.Status == AgentTaskStatus.Dispatched || t.Status == AgentTaskStatus.Working)
            .ToListAsync(ct);
        var blocked = await _db.AgentTasks.AsNoTracking()
            .Where(t => t.Status == AgentTaskStatus.Blocked)
            .Where(AgentTaskRoles.NotSpecialist)
            .ToListAsync(ct);
        // CARD-0231: an unacknowledged pre-dispatch failure is counted until the reminder
        // disarms, and is NOT subject to RecentFailure's 24h window or its cap of 20.
        var unacknowledged = await _db.AgentTasks.AsNoTracking()
            .Where(t => t.Status == AgentTaskStatus.Failed
                && t.DispatchedAt == null
                && t.NextCheckAt != null)
            .ToListAsync(ct);
        var failed = await _db.AgentTasks.AsNoTracking()
            .Where(t => t.Status == AgentTaskStatus.Failed
                && t.CompletedAt != null
                && t.CompletedAt >= since
                && !(t.DispatchedAt == null && t.NextCheckAt != null))
            .OrderByDescending(t => t.CompletedAt)
            .Take(RecentFailureCap)
            .ToListAsync(ct);

        var subjects = open.Concat(blocked).Concat(failed).Concat(unacknowledged).ToList();
        var costs = await LoadSubtreeCostsAsync(subjects, ct);
        var checkDigests = await LoadLatestCheckDigestsAsync(subjects, ct);

        var routingBlocked = blocked
            .Where(t => ComplexityRoutingService.IsListGoverned(t)
                && t.FailureReason is not null
                && t.FailureReason.StartsWith(ComplexityRoutingService.RoutingExhaustedPrefix, StringComparison.Ordinal))
            .ToList();
        var questionBlocked = blocked.Except(routingBlocked).ToList();
        items.AddRange(await BuildBlockedAsync(questionBlocked, costs, checkDigests, ct));
        items.AddRange(await BuildRoutingExhaustedItemsAsync(routingBlocked, costs, ct));
        items.AddRange(await BuildCardNeedsDecisionAsync(ct));
        items.AddRange(await BuildImportedIssueNeedsReviewAsync(ct));
        items.AddRange(await BuildCardStalledAsync(now, ct));
        var openItems = await BuildOpenTaskItemsAsync(
            open, now, costs, checkDigests, attachedIncidents, includeProgressProbe, ct);
        items.AddRange(openItems);
        items.AddRange(await BuildTaskInputUnreadableItemsAsync(open.Concat(blocked).ToList(), ct));
        var parkedPage = await BuildParkedMessageItemsAsync(parkedSkip, parkedLimit, ct);
        items.AddRange(parkedPage.Items);
        items.AddRange(await BuildCallerNoteUndeliveredItemsAsync(now, ct));
        items.AddRange(await BuildUnreadReportItemsAsync(_db, now, ct));
        items.AddRange(await BuildSupervisionNoticeItemsAsync(ct));
        items.AddRange(await BuildPendingNotesAgedItemsAsync(now, ct));
        items.AddRange(await BuildLandItemsAsync(now, ct));
        items.AddRange(await BuildDispatchHeldItemsAsync(now, ct));
        items.AddRange(await BuildCardlessDetailsNoPromptItemsAsync(now, ct));
        items.AddRange(await BuildInboundUnconsumedItemsAsync(since, ct));
        // CARD-1156: ahead of the recent-incident sweep, so a current standing boot episode's Error
        // receipt that the projection read is struck off it rather than reported a second time
        // under another name (a failed optional receipt read attaches none).
        items.AddRange(await BuildBootReplyMissingItemsAsync(now, since, attachedIncidents, ct));
        items.AddRange(await BuildRecentIncidentItemsAsync(since, attachedIncidents, ct));
        // CARD-2436 D-3: RunnerForceRetired is Warning, below the recent-incident floor; one reset row per incident.
        items.AddRange(RunnerRetireService.ResetAttention(await _db.AgentIncidents.AsNoTracking()
            .Where(i => i.Kind == AgentIncidentKind.RunnerForceRetired && i.CreatedAt >= since)
            .ToListAsync(ct), since));
        items.AddRange(BuildFailureUnacknowledgedItems(unacknowledged, costs, checkDigests));
        items.AddRange(await BuildOrchestratorInvestigationItemsAsync(since, ct));
        items.AddRange(await BuildOrchestratorWorkspaceItemsAsync(since, ct));
        items.AddRange(await BuildRemoteControlModalItemsAsync(ct));
        items.AddRange(await BuildQueuedInputStuckItemsAsync(since, ct));
        items.AddRange(await BuildHerdrSupervisionHeldItemsAsync(ct));
        items.AddRange(await BuildStandingContinuityItemsAsync(ct));
        items.AddRange(await BuildChannelOutboundDeliveryItemsAsync(ct));
        items.AddRange(await BuildAgentOutlivedTaskItemsAsync(now, ct));
        items.AddRange(await BuildRunnerSeatReleaseItemsAsync(since, ct));
        items.AddRange(await BuildSettlementSyncDebtItemsAsync(now, ct));
        // One local List for both stop evidence and disagreement. Remote liveness is the
        // CARD-0679 cached live/unknown inventory, never an RPC to an unavailable runner.
        var runnerSessions = await TryListRunnerSessionsAsync(ct);
        var remoteLive = (_runnerDirectory?.LiveRemoteSessionIds() ?? []).ToHashSet();
        var remoteUnknown = (_runnerDirectory?.UnknownRemoteSessionIds() ?? []).ToHashSet();
        items.AddRange(await BuildSessionLeakItemsAsync(now, runnerSessions, remoteLive, remoteUnknown, ct));
        items.AddRange(await BuildZombieCensusItemsAsync(ct));
        var alarmSnapshot = _alarms?.Current;
        items.AddRange(BuildRunnerUnavailableItems(alarmSnapshot));
        items.AddRange(BuildJournalStaleItems(alarmSnapshot));
        items.AddRange(BuildWorkspaceDiskLowItems(_timeProvider.GetUtcNow()));
        items.AddRange(BuildHostIoWaitItems(_hostIoWaitAttention?.Snapshot() ?? []));
        if (_attention.SeatWatchEnabled)
        {
            var occupancy = _seats?.Current;
            items.AddRange(BuildSeatIdleItems(occupancy, now));
            items.AddRange(BuildOccupancyDivergenceItems(occupancy, now));
            items.AddRange(BuildSlotOrphanItems(occupancy, now));
        }
        var supervision = await BuildSupervisionVisibilityItemsAsync(now, ct);
        // CARD-0691 already folds a Stopping session's Failed task into the one SessionStopStuck
        // feed row. A second FailedTaskSessionHeld row would split that contract.
        var stopStuckSessions = items
            .Where(item => item.Kind == AttentionKind.SessionStopStuck && item.SessionId is not null)
            .Select(item => item.SessionId!.Value)
            .ToHashSet();
        if (stopStuckSessions.Count > 0)
        {
            supervision.RemoveAll(item => item.Kind == AttentionKind.FailedTaskSessionHeld
                && item.SessionId is Guid sid
                && stopStuckSessions.Contains(sid));
        }
        items.AddRange(supervision);
        var heldSessions = supervision
            .Where(item => item.Kind == AttentionKind.FailedTaskSessionHeld && item.SessionId is not null)
            .Select(item => item.SessionId!.Value)
            .ToHashSet();
        if (heldSessions.Count > 0)
        {
            items.RemoveAll(item => item.SessionId is Guid sid
                && heldSessions.Contains(sid)
                && item.Kind is AttentionKind.SeatIdle or AttentionKind.SlotOrphan);
        }
        items.AddRange(await BuildModelAvailabilityHoldItemsAsync(now, ct));
        items.AddRange(await BuildCapacityRecoveryExhaustedItemsAsync(now, ct));
        items.AddRange(await BuildCompactionContinuationItemsAsync(ct));
        items.AddRange(await BuildStandingSpecialistHealthItemsAsync(ct));
        items.AddRange(await BuildScheduleMisfireItemsAsync(now, ct));
        items.AddRange(await BuildDelegationCapabilityItemsAsync(since, ct));
        items.AddRange(BuildRecentFailureItems(failed, costs, checkDigests));

        // Asked unconditionally, because RunnerConsulted is a claim about whether anybody asked and a
        // flag that is hard-coded false is not a claim at all. ONE call: the diff below consumes this
        // same list rather than asking the runner a second question about the same moment.
        if (runnerSessions is not null)
        {
            // The sessions the task pass has just pronounced dead. A disagreement row about one of
            // them is not a second opinion, it is the reason those rows are wrong — so it says so.
            var deadSessions = openItems
                .Where(i => i.Kind == AttentionKind.DeadSession && i.SessionId is not null)
                .Select(i => i.SessionId!.Value)
                .ToHashSet();
            items.AddRange(await BuildSessionDisagreementItemsAsync(runnerSessions, deadSessions, ct));
        }

        // Severity first — a row's rank IS its severity — then oldest-stuck first inside a band, so
        // the thing that has been waiting longest is the thing at the top of its group.
        var ordered = items
            .OrderByDescending(i => i.Severity)
            .ThenBy(i => i.SinceUtc ?? DateTime.MaxValue)
            .ToList();

        var kindCounts = ordered
            .GroupBy(i => i.Kind)
            .Select(g => new AttentionKindCountDto(g.Key, g.Count()))
            .OrderByDescending(c => c.Count)
            .ThenBy(c => c.Kind)
            .ToList();
        // Paging limits bodies, while badges and the census retain the complete count.
        kindCounts.RemoveAll(c => c.Kind == AttentionKind.ParkedMessage);
        if (parkedPage.Total > 0)
            kindCounts.Add(new AttentionKindCountDto(AttentionKind.ParkedMessage, parkedPage.Total));
        kindCounts = kindCounts.OrderByDescending(c => c.Count).ThenBy(c => c.Kind).ToList();
        // The census is the sweep. The floor only chooses which rows this response carries.
        var visible = minSeverity is { } floor
            ? ordered.Where(i => i.Severity >= floor).ToList()
            : ordered;

        return new AttentionDto(now, runnerSessions is not null, visible, kindCounts,
            parkedPage.Truncated, parkedPage.NextSkip);
    }

    /// <summary>
    /// Lightweight badge counts. It preserves every normal attention predicate except the workspace
    /// progress probe, which the badge neither displays nor needs to trigger.
    /// </summary>
    public async Task<AttentionSummaryDto> GetSummaryAsync(CancellationToken ct) =>
        AttentionSummaryDto.From(await GetAsync(ct, includeProgressProbe: false));

    // ---- condition 1: a delegate asked a question ------------------------------------------------

    private async Task<List<AttentionItemDto>> BuildBlockedAsync(
        IReadOnlyList<AgentTask> blocked,
        IReadOnlyDictionary<Guid, decimal> costs,
        IReadOnlyDictionary<Guid, CheckExplanation> checkDigests,
        CancellationToken ct)
    {
        var items = new List<AttentionItemDto>();
        if (blocked.Count == 0)
            return items;

        // SinceUtc wants the moment the task BECAME blocked. Two paths write that event and they do
        // not agree on its type: the dispatcher's BlockAsync and the settlement-path question
        // detector both write Blocked, but a merge-back conflict sets Status = Blocked while
        // writing a CONFLICTED event (AgentTaskReplyService). Reading only Blocked events would
        // silently date every conflicted task to its dispatch instead.
        var ids = blocked.Select(t => t.Id).ToList();
        var events = await _db.AgentTaskEvents.AsNoTracking()
            .Where(e => ids.Contains(e.AgentTaskId)
                && (e.Type == AgentTaskEventType.Blocked || e.Type == AgentTaskEventType.Conflicted))
            .Select(e => new { e.AgentTaskId, e.At, e.Type, e.Detail })
            .ToListAsync(ct);
        var blockedAt = events
            .GroupBy(e => e.AgentTaskId)
            .ToDictionary(g => g.Key, g => g.Max(e => e.At));
        var latestBlock = events
            .GroupBy(e => e.AgentTaskId)
            .ToDictionary(g => g.Key, g => g.OrderBy(e => e.At).Last());
        var latestType = latestBlock.ToDictionary(p => p.Key, p => p.Value.Type);
        var mergeChildren = await _db.AgentTasks.AsNoTracking()
            .Where(t => t.ParentTaskId != null && ids.Contains(t.ParentTaskId.Value)
                && t.Role == AgentTaskRole.Merge
                && (t.Status == AgentTaskStatus.Queued || t.Status == AgentTaskStatus.Dispatched
                    || t.Status == AgentTaskStatus.Working || t.Status == AgentTaskStatus.Blocked))
            .Select(t => new { t.ParentTaskId, t.Id, t.CreatedAt })
            .ToListAsync(ct);
        var mergeByParent = mergeChildren
            .GroupBy(t => t.ParentTaskId!.Value)
            .ToDictionary(g => g.Key, g => g.OrderByDescending(t => t.CreatedAt).First().Id);

        foreach (var task in blocked)
        {
            var at = blockedAt.TryGetValue(task.Id, out var stamp) ? stamp : task.DispatchedAt;
            var kind = ClassifyBlocked(task, latestType.GetValueOrDefault(task.Id));
            var quotaAlias = kind == BlockedKind.SubscriptionQuota
                ? await _db.ModelAvailabilityHolds.AsNoTracking()
                    .Where(h => h.SourceTaskId == task.Id)
                    .OrderByDescending(h => h.HitAt)
                    .Select(h => h.ModelAlias)
                    .FirstOrDefaultAsync(ct)
                : null;

            // FailureReason is what the dispatcher and the conflict path write; the question path
            // writes the delegate's own words to Result and leaves FailureReason null. Preferring
            // the reason keeps a conflict readable. For a question, extract the trailing question
            // so a long report does not bury it past the 400-char evidence head (CARD-0033).
            // CARD-1503: a question asked after a Reply is the latest Block's detail, not Result.
            var primary = BlockedContextBuilder.AttentionPrimary(task,
                latestBlock.TryGetValue(task.Id, out var block) && block.Type == AgentTaskEventType.Blocked
                    ? block.Detail : null);
            var inspectionReason = task.AgentSessionId is null && task.DispatchedAt is null
                ? DispatchInspectionDiagnostics.InspectionReason(task.FailureReason) : null;
            var headline = kind switch
            {
                BlockedKind.MergeConflict when mergeByParent.TryGetValue(task.Id, out var mergeId) =>
                    $"Blocked — merge conflict; task {DelegationReportFormatter.Short(mergeId)} is resolving it",
                BlockedKind.MergeConflict => "Blocked — merge conflict.",
                BlockedKind.CostCeiling => "Blocked — run cost ceiling reached.",
                BlockedKind.SubscriptionQuota => "Blocked — provider usage quota exceeded.",
                _ => "Blocked — waiting on a human answer.",
            };
            if (inspectionReason is not null)
            {
                headline = "Blocked — base inspection needs attention.";
                primary = DispatchInspectionDiagnostics.Recovery(inspectionReason, task.FailureReason);
            }
            var canContinue = kind == BlockedKind.Question
                && task.AgentSessionId is not null
                && !string.IsNullOrWhiteSpace(task.StandingAuthority);
            var actions = kind is BlockedKind.CostCeiling or BlockedKind.SubscriptionQuota
                ? new[] { AttentionAction.Cancel, AttentionAction.Escalate }
                : canContinue
                    ? new[] { AttentionAction.Continue, AttentionAction.Reply, AttentionAction.Cancel, AttentionAction.Escalate }
                    : new[] { AttentionAction.Reply, AttentionAction.Cancel, AttentionAction.Escalate };
            if (inspectionReason is not null) actions = [AttentionAction.OpenDrawer, AttentionAction.Cancel];

            items.Add(new AttentionItemDto(
                AttentionKind.BlockedQuestion,
                AlertSeverity.Critical,
                task.Id,
                task.AgentSessionId,
                task.AgentId,
                null,
                task.Title,
                headline,
                Evidence(primary, checkDigests.GetValueOrDefault(task.Id)),
                at,
                costs.GetValueOrDefault(task.Id),
                actions,
                ModelKind: kind == BlockedKind.SubscriptionQuota ? task.AgentKind.ToString() : null,
                ModelAlias: quotaAlias,
                ConditionKey: inspectionReason is not null ? $"dispatch-base-inspection:{task.Id:N}"
                    : kind == BlockedKind.SubscriptionQuota
                    ? $"quota-blocked:{task.Id:N}" : null));
        }

        return items;
    }

    private static BlockedKind ClassifyBlocked(AgentTask task, AgentTaskEventType latestBlockType)
    {
        if (task.FailureCode == AgentTaskFailureCode.SubscriptionQuotaExceeded)
            return BlockedKind.SubscriptionQuota;
        if (latestBlockType == AgentTaskEventType.Conflicted)
            return BlockedKind.MergeConflict;
        if (task.FailureReason is { } reason)
        {
            if (reason.StartsWith(BlockedQuestion.CostCeilingPrefix, StringComparison.Ordinal))
                return BlockedKind.CostCeiling;
            if (reason.StartsWith(ComplexityRoutingService.RoutingExhaustedPrefix, StringComparison.Ordinal))
                return BlockedKind.RoutingExhausted;
        }

        return BlockedKind.Question;
    }

    // ---- CARD-0090: a complexity chain has no available candidate --------------------------------

    private async Task<List<AttentionItemDto>> BuildRoutingExhaustedItemsAsync(
        IReadOnlyList<AgentTask> blocked,
        IReadOnlyDictionary<Guid, decimal> costs,
        CancellationToken ct)
    {
        if (blocked.Count == 0)
            return [];

        // CARD-0090 D7 / CARD-0322 D7: group per list source — chain cell, or the current pin
        // grain (card, else stage). Recomputed from live rows so a cleared pin does not keep
        // grouping under a gone list.
        var liveCells = await LoadLiveGoverningCellsAsync(blocked, ct);
        var cardIds = blocked.Where(t => t.CardId is not null).Select(t => t.CardId!.Value).Distinct().ToList();
        var cards = cardIds.Count == 0
            ? new Dictionary<Guid, Card>()
            : await _db.Cards.AsNoTracking()
                .Where(c => cardIds.Contains(c.Id))
                .ToDictionaryAsync(c => c.Id, ct);
        var now = _timeProvider.GetUtcNow().UtcDateTime;
        var pins = await _db.RoutingPins.AsNoTracking()
            .Where(p => p.ClearedAt == null && (p.NotAfter == null || p.NotAfter > now))
            .ToListAsync(ct);

        string PinKey(AgentTask t)
        {
            RoutingPin? cardPin = t.CardId is Guid cid
                ? pins.Find(p => p.CardId == cid && p.Role == t.Role)
                : null;
            var stagePin = pins.Find(p => p.CardId == null && p.Role == t.Role);
            var pin = cardPin ?? stagePin;
            if (pin is null)
                return $"pin:gone {t.Role}";
            if (pin.CardId is null)
                return $"pin:stage {pin.Role}";
            var ident = pin.CardId is Guid pid && cards.TryGetValue(pid, out var card)
                ? card.Identifier
                : pin.CardId.ToString();
            return $"pin:{ident} {pin.Role}";
        }

        string GroupKey(AgentTask t)
        {
            if (t.RoutingPinId is not null && t.Complexity is { } both)
            {
                var pinTail = PinKey(t);
                if (pinTail.StartsWith("pin:", StringComparison.Ordinal))
                    pinTail = pinTail["pin:".Length..];
                return $"pin+chain:{pinTail}/{both}";
            }

            if (t.RoutingPinId is not null)
                return PinKey(t);

            if (t.Complexity is { } complexity)
            {
                var role = liveCells.Contains((t.Role, complexity)) ? t.Role : (AgentTaskRole?)null;
                return role is { } r ? $"chain:{r}/{complexity}" : $"chain:{complexity}";
            }

            return "pin:unknown";
        }

        static string TitleFor(string key)
        {
            const string pinChain = "pin+chain:";
            if (key.StartsWith(pinChain, StringComparison.Ordinal))
            {
                var tail = key[pinChain.Length..];
                const string stagePrefix = "stage ";
                if (tail.StartsWith(stagePrefix, StringComparison.Ordinal))
                    return $"{tail[stagePrefix.Length..]} pin+chain exhausted";
                return $"{tail} pin+chain exhausted";
            }

            const string pinStage = "pin:stage ";
            if (key.StartsWith(pinStage, StringComparison.Ordinal))
                return $"{key[pinStage.Length..]} stage pin exhausted";
            if (key.StartsWith("pin:", StringComparison.Ordinal))
                return $"{key["pin:".Length..]} pin exhausted";
            if (key.StartsWith("chain:", StringComparison.Ordinal))
                return $"{key["chain:".Length..]} chain exhausted";
            return "routing exhausted";
        }

        var grouped = blocked
            .GroupBy(GroupKey)
            .OrderBy(g => g.Key)
            .ToList();

        var items = new List<AttentionItemDto>(grouped.Count);
        foreach (var group in grouped)
        {
            var ordered = group.OrderBy(t => t.CreatedAt).ToList();
            var oldest = ordered[0];
            var title = TitleFor(group.Key);
            Guid? cardId = ordered.Select(t => t.CardId).Distinct().Count() == 1 ? oldest.CardId : null;
            Guid? boardId = cardId is Guid id && cards.TryGetValue(id, out var card) ? card.BoardId : null;
            var headline = oldest.FailureReason
                ?? title;
            if (ordered.Count > 1)
                headline += $" {ordered.Count} tasks waiting";

            var evidenceBits = ordered.Select(t =>
            {
                var cardBit = t.CardId is Guid cid && cards.TryGetValue(cid, out var c)
                    ? c.Identifier
                    : "no card";
                return $"{DelegationReportFormatter.Short(t.Id)} {cardBit} {t.Role}";
            });

            items.Add(new AttentionItemDto(
                AttentionKind.RoutingExhausted,
                AlertSeverity.Error,
                oldest.Id,
                null,
                oldest.AgentId,
                null,
                title,
                headline,
                string.Join("\n", evidenceBits),
                oldest.CreatedAt,
                costs.GetValueOrDefault(oldest.Id),
                [AttentionAction.OpenDrawer, AttentionAction.OpenCard],
                CardId: cardId,
                BoardId: boardId));
        }

        return items;
    }

    /// <summary>
    /// Live (Role, Complexity) cells among the blocked tasks' keys. Expired <c>NotAfter</c>
    /// rows are treated as absent (read-only; the walker lazily clears them on the next walk).
    /// </summary>
    private async Task<HashSet<(AgentTaskRole Role, TaskComplexity Complexity)>> LoadLiveGoverningCellsAsync(
        IReadOnlyList<AgentTask> blocked,
        CancellationToken ct)
    {
        var pairs = blocked
            .Where(t => t.Complexity is not null)
            .Select(t => (t.Role, Complexity: t.Complexity!.Value))
            .Distinct()
            .ToList();
        if (pairs.Count == 0)
            return [];

        var roles = pairs.Select(p => p.Role).Distinct().ToList();
        var complexities = pairs.Select(p => p.Complexity).Distinct().ToList();
        var now = _timeProvider.GetUtcNow().UtcDateTime;
        var live = await _db.ComplexityChains.AsNoTracking()
            .Where(c => c.ClearedAt == null
                && c.Role != null
                && complexities.Contains(c.Complexity)
                && (c.NotAfter == null || c.NotAfter > now))
            .Select(c => new { c.Role, c.Complexity })
            .ToListAsync(ct);

        var wanted = pairs.ToHashSet();
        var cells = new HashSet<(AgentTaskRole Role, TaskComplexity Complexity)>();
        foreach (var row in live)
        {
            if (row.Role is not { } role)
                continue;
            if (!roles.Contains(role))
                continue;
            var key = (role, row.Complexity);
            if (wanted.Contains(key))
                cells.Add(key);
        }

        return cells;
    }

    // ---- condition 2: a card is parked on a human decision --------------------------------------

    private async Task<List<AttentionItemDto>> BuildCardNeedsDecisionAsync(CancellationToken ct)
    {
        var moves = await _db.CardRevisions.AsNoTracking()
            .Where(r => (r.Kind == CardRevisionKind.Move || r.Kind == CardRevisionKind.Reopen)
                && r.ToStatus == CardStatus.NeedsDecision)
            .Include(r => r.Card)
            .Where(r => r.Card.Status == CardStatus.NeedsDecision && r.Card.ArchivedAt == null)
            .ToListAsync(ct);

        return moves
            .GroupBy(r => r.CardId)
            .Select(g => g.OrderByDescending(r => r.RevisionNumber).First())
            .Select(r => new AttentionItemDto(
                AttentionKind.CardNeedsDecision,
                AlertSeverity.Critical,
                null,
                null,
                null,
                null,
                $"{r.Card.Identifier} — {r.Card.Title}",
                "Needs a decision — nobody can move this but you.",
                r.Reason ?? "No decision question was recorded.",
                r.CreatedAt,
                null,
                [AttentionAction.OpenCard],
                r.CardId,
                r.Card.BoardId))
            .ToList();
    }

    // ---- CARD-0327: an unrated import from a non-operator, still in Backlog ---------------------

    /// <summary>
    /// Import-origin, judged not an operator, still Auto, still Backlog, not archived. Every
    /// input is a durable column, so this is a read-time projection with nothing stored — the
    /// <see cref="BuildCardNeedsDecisionAsync"/> precedent. Rating, moving, or archiving
    /// clears it.
    /// </summary>
    private async Task<List<AttentionItemDto>> BuildImportedIssueNeedsReviewAsync(CancellationToken ct)
    {
        var refs = await _db.ExternalIssueRefs.AsNoTracking()
            .Include(r => r.Card)
            .Where(r => r.Origin == ExternalIssueOrigin.ExternalImport
                && r.AuthorIsOperator == false
                && r.Card.ImportanceProvenance == CardImportanceProvenance.Auto
                && r.Card.Status == CardStatus.Backlog
                && r.Card.ArchivedAt == null)
            .ToListAsync(ct);

        return refs
            .Select(r =>
            {
                var author = string.IsNullOrWhiteSpace(r.Author) ? "unknown" : r.Author.Trim();
                return new AttentionItemDto(
                    AttentionKind.ImportedIssueNeedsReview,
                    AlertSeverity.Warning,
                    null,
                    null,
                    null,
                    null,
                    $"{r.Card.Identifier} — {r.Card.Title}",
                    $"Raised on GitHub by {author} (not an operator) — nobody has rated it.",
                    BuildImportedIssueReviewEvidence(r.Card, r, author),
                    r.Card.CreatedAt,
                    null,
                    [AttentionAction.OpenCard],
                    r.CardId,
                    r.Card.BoardId);
            })
            .ToList();
    }

    private static string BuildImportedIssueReviewEvidence(Card card, ExternalIssueRef issueRef, string author)
    {
        var firstLine = FirstLine(card.Description);
        var command = $"""
            scripts/antiphon delegate create --card {card.Identifier} --role Debug --goal-file <brief.md>, where <brief.md> holds:
            Triage GitHub issue {issueRef.ExternalKey} (raised by {author}, not an operator). Answer, in under 300 words:
            (1) is it real — reproduce or cite the code path; (2) is it feasible — name the owner file(s)
            and rough size (S/M/L); (3) suggested importance (Low|Normal|High) and why. Post the answer
            with POST /api/cards/{card.Identifier}/discussion (author "triage-delegate"). Do NOT edit the card's
            importance — the rating is the human's act and is what clears the review marker.
            """;

        var bits = new List<string>();
        if (!string.IsNullOrWhiteSpace(issueRef.ExternalKey))
            bits.Add(issueRef.ExternalKey);
        if (!string.IsNullOrWhiteSpace(issueRef.Url))
            bits.Add(issueRef.Url);
        if (firstLine.Length > 0)
            bits.Add(firstLine);
        bits.Add(command);
        return string.Join('\n', bits);
    }

    private static string FirstLine(string text)
    {
        if (string.IsNullOrEmpty(text))
            return "";
        var newline = text.IndexOfAny(['\r', '\n']);
        return (newline < 0 ? text : text[..newline]).Trim();
    }

    // ---- a card in In Progress with nobody on it (CARD-0040) ------------------------------------

    /// <summary>
    /// In Progress, past <c>StaleAfterDays</c>, with no open bound task, no live session and no
    /// owning card session. Every input is a durable row, so this is a read-time projection with
    /// nothing stored — the <see cref="BuildCardNeedsDecisionAsync"/> precedent.
    /// </summary>
    /// <remarks>
    /// Detection only (CARD-0153's rule): the row exists to be seen, and nothing here un-stalls
    /// anything. It is deliberately NOT in the away digest — a Warning is not "needs you now".
    /// </remarks>
    private async Task<List<AttentionItemDto>> BuildCardStalledAsync(DateTime now, CancellationToken ct)
    {
        var threshold = now.AddDays(-Math.Max(1, _cardTransitions.StaleAfterDays));

        var candidates = await _db.Cards.AsNoTracking()
            .Where(c => c.Status == CardStatus.InProgress
                && c.ArchivedAt == null
                // The RunAttempt / card-spawn path owns this one; its own liveness rules apply.
                && c.OwnerSessionId == null
                && !_db.AgentTasks.Where(AgentTaskRoles.NotSpecialist).Any(t => t.CardId == c.Id
                    && (t.Status == AgentTaskStatus.Dispatched
                        || t.Status == AgentTaskStatus.Working
                        || t.Status == AgentTaskStatus.Blocked))
                && !_db.AgentSessions.Any(s => s.CardId == c.Id
                    && (s.Status == SessionStatus.Created
                        || s.Status == SessionStatus.Starting
                        || s.Status == SessionStatus.Running
                        || s.Status == SessionStatus.Stopping)))
            .Select(c => new { c.Id, c.BoardId, c.Identifier, c.Title, c.StartedAt, c.UpdatedAt })
            .ToListAsync(ct);
        if (candidates.Count == 0)
            return [];

        var cardIds = candidates.Select(c => c.Id).ToList();

        // "Entered In Progress at": the latest Move/Reopen INTO In Progress. Without history the
        // card's StartedAt is the first active landing, which is the honest answer for a card
        // nobody has moved since the revision log began; UpdatedAt is the last resort.
        var enteredAt = (await _db.CardRevisions.AsNoTracking()
                .Where(r => cardIds.Contains(r.CardId)
                    && (r.Kind == CardRevisionKind.Move || r.Kind == CardRevisionKind.Reopen)
                    && r.ToStatus == CardStatus.InProgress)
                .Select(r => new { r.CardId, r.CreatedAt })
                .ToListAsync(ct))
            .GroupBy(r => r.CardId)
            .ToDictionary(g => g.Key, g => g.Max(r => r.CreatedAt));

        var lastTasks = (await _db.AgentTasks.AsNoTracking()
                .Where(t => t.CardId != null && cardIds.Contains(t.CardId!.Value))
                .Where(AgentTaskRoles.NotSpecialist)
                .Select(t => new
                {
                    t.Id,
                    CardId = t.CardId!.Value,
                    t.Status,
                    t.CompletedAt,
                    t.DispatchedAt,
                    t.CreatedAt,
                    t.FailureReason,
                })
                .ToListAsync(ct))
            .GroupBy(t => t.CardId)
            .ToDictionary(
                g => g.Key,
                g => g.OrderByDescending(t => t.CompletedAt ?? t.DispatchedAt ?? t.CreatedAt).First());

        var items = new List<AttentionItemDto>();
        foreach (var card in candidates)
        {
            var since = enteredAt.TryGetValue(card.Id, out var moved)
                ? moved
                : card.StartedAt ?? card.UpdatedAt;
            if (since > threshold)
                continue;

            string evidence;
            if (lastTasks.TryGetValue(card.Id, out var task))
            {
                var at = task.CompletedAt ?? task.DispatchedAt ?? task.CreatedAt;
                evidence = $"last task {DelegationReportFormatter.Short(task.Id)} {task.Status} "
                    + $"on {at:dd MMM}";
                if (!string.IsNullOrWhiteSpace(task.FailureReason))
                    evidence += $": {Excerpt(task.FailureReason)}";
            }
            else
            {
                evidence = "no task has ever been bound to this card";
            }

            var days = Math.Max(1, (int)Math.Floor((now - since).TotalDays));
            items.Add(new AttentionItemDto(
                AttentionKind.CardStalled,
                AlertSeverity.Warning,
                null,
                null,
                null,
                null,
                $"{card.Identifier} — {card.Title}",
                $"In Progress for {days} days with nobody on it.",
                evidence,
                since,
                null,
                [AttentionAction.OpenCard],
                card.Id,
                card.BoardId));
        }

        return items;
    }

    // ---- conditions 3-8: the open-task conditions, first match wins ------------------------------

    private async Task<List<AttentionItemDto>> BuildOpenTaskItemsAsync(
        IReadOnlyList<AgentTask> open,
        DateTime now,
        IReadOnlyDictionary<Guid, decimal> costs,
        IReadOnlyDictionary<Guid, CheckExplanation> checkDigests,
        HashSet<Guid> attachedIncidents,
        bool includeProgressProbe,
        CancellationToken ct)
    {
        var items = new List<AttentionItemDto>();
        if (open.Count == 0)
            return items;

        var sessionIds = open
            .Where(t => t.AgentSessionId is not null)
            .Select(t => t.AgentSessionId!.Value)
            .Distinct()
            .ToList();

        var sessions = await _db.AgentSessions.AsNoTracking()
            .Where(s => sessionIds.Contains(s.Id))
            .Select(s => new { s.Id, s.Status, s.EndedAt, s.FailureReason, s.TerminationSource, s.ExitCode, s.LaunchBlock, s.ExitSignal, s.ExitStopIntentJson })
            .ToListAsync(ct);
        var sessionById = sessions.ToDictionary(
            s => s.Id,
            s => new AgentTaskLiveness.SessionSnapshot(
                s.Status, s.EndedAt, s.FailureReason, s.TerminationSource, s.ExitCode, s.LaunchBlock, s.ExitSignal,
                    SessionExitEvidence.ReadIntent(s.ExitStopIntentJson)));

        // "Has the session written anything at all" — the FailNeverStartedAsync predicate, asked in
        // one query for the whole candidate set rather than once per task.
        var withTranscript = (await _db.TranscriptEntries.AsNoTracking()
                .Where(e => sessionIds.Contains(e.AgentSessionId))
                .Select(e => e.AgentSessionId)
                .Distinct()
                .ToListAsync(ct))
            .ToHashSet();

        var uncorrelated = await _db.AgentIncidents.AsNoTracking()
            .Where(i => i.Kind == AgentIncidentKind.DelegateReportUncorrelated
                && i.SessionId != null
                && sessionIds.Contains(i.SessionId!.Value))
            .Select(i => new { i.Id, i.SessionId, i.Message, i.CreatedAt })
            .ToListAsync(ct);

        var briefs = await _db.SessionQueuedMessages.AsNoTracking()
            .Where(m => m.Origin == QueuedMessageOrigin.Delegation
                && sessionIds.Contains(m.AgentSessionId))
            .Select(m => new { m.AgentSessionId, m.Body, m.Status, m.CreatedAt })
            .ToListAsync(ct);
        var pendingDelegationCounts = briefs
            .Where(m => m.Status == QueuedMessageStatus.Pending)
            .GroupBy(m => m.AgentSessionId)
            .ToDictionary(group => group.Key, group => group.Count());

        // CARD-0738. Closed or archived cards among this open set. One query, then a first-match
        // arm: the close is the cause, and a task created after it is legitimate later work.
        var openCardIds = open.Where(t => t.CardId is not null).Select(t => t.CardId!.Value).Distinct().ToList();
        var closedCards = await _db.Cards.AsNoTracking()
            .Where(c => openCardIds.Contains(c.Id)
                && (c.Status == CardStatus.Done || c.Status == CardStatus.Canceled || c.ArchivedAt != null))
            .Select(c => new
            {
                c.Id,
                c.Identifier,
                c.BoardId,
                c.Status,
                c.CompletedAt,
                c.TerminalReason,
                c.ArchivedAt,
                c.ArchivedReason,
            })
            .ToDictionaryAsync(c => c.Id, ct);

        // CARD-0288: newest TurnEnd + assistant rows that carry a report token, scoped to this
        // open-task session set. Do not table-scan TranscriptEntries.
        var newestTurnEnds = (await _db.TranscriptEntries.AsNoTracking()
                .Where(e => sessionIds.Contains(e.AgentSessionId) && e.Kind == TranscriptKinds.TurnEnd)
                .Select(e => new { e.AgentSessionId, e.Sequence, e.CreatedAt, e.Kind, e.StopReason })
                .ToListAsync(ct))
            .GroupBy(e => e.AgentSessionId)
            .ToDictionary(g => g.Key, g => g.OrderByDescending(e => e.Sequence).First());
        var reportTextsBySession = (await _db.TranscriptEntries.AsNoTracking()
                .Where(e => sessionIds.Contains(e.AgentSessionId)
                    && e.Kind == TranscriptKinds.AssistantText
                    && e.Text != null
                    && e.Text.Contains("[antiphon-report:"))
                .Select(e => new { e.AgentSessionId, e.Text })
                .ToListAsync(ct))
            .GroupBy(e => e.AgentSessionId)
            .ToDictionary(g => g.Key, g => g.Select(x => x.Text!).ToList());

        // CARD-0547 D-5: one events query for the whole open set.
        var obligations = await CommitRecoveryObligations.LoadUnresolvedAsync(
            new CommitRecoveryObligationsStore(_db), open.Select(t => t.Id).ToArray(), ct);
        var commitRecoveryHold = TimeSpan.FromMinutes(_delegation.CommitRecoveryHoldMinutes);

        foreach (var task in open)
        {
            AgentTaskLiveness.SessionSnapshot? session =
                task.AgentSessionId is Guid sid && sessionById.TryGetValue(sid, out var row) ? row : null;
            var elapsed = task.DispatchedAt is { } dispatched ? now - dispatched : (TimeSpan?)null;
            var digest = checkDigests.GetValueOrDefault(task.Id);
            var cost = costs.GetValueOrDefault(task.Id);

            // 0. CommitRecoveryPending (CARD-0547). First: it explains why every later arm is not
            // being acted on — both sweeps hold this task while settlement can still record the
            // commit. Fixed two-minute visibility so an ordinary seconds-long settlement never
            // flashes. Evidence is passed whole: the recipe and the abandon request must survive.
            if (obligations.TryGetValue(task.Id, out var pending)
                && now - pending[0].StartedAt > CommitRecoveryVisibleAfter)
            {
                var oldest = pending[0];
                var heldFor = now - oldest.StartedAt;
                items.Add(new AttentionItemDto(
                    AttentionKind.CommitRecoveryPending,
                    AlertSeverity.Error,
                    task.Id,
                    task.AgentSessionId,
                    task.AgentId,
                    null,
                    task.Title,
                    "Settled and committed under the gate; the record could not be saved. "
                    + $"Held for recovery {Duration(heldFor)} of {_delegation.CommitRecoveryHoldMinutes} min.",
                    CommitRecoveryEvidence(task.Id, oldest, commitRecoveryHold),
                    oldest.StartedAt,
                    cost,
                    [AttentionAction.OpenDrawer, AttentionAction.Cancel]));
                continue;
            }

            // 3. DeadSession. The predicate and its wording are BOTH shared with the dispatcher's
            // dead-session sweep (CARD-0021) — this projection surfaces the state and that sweep
            // acts on it, so a row here the sweep would not fail (or the reverse) would be a defect
            // with no single place to fix it. See AgentTaskLiveness.
            if (AgentTaskLiveness.IsDeadSession(task.AgentSessionId, session))
            {
                var what = AgentTaskLiveness.Describe(task.AgentSessionId, session);
                var classified = AgentTaskLiveness.ClassifyFailure(task.AgentSessionId, session,
                    task.AgentSessionId is Guid id && withTranscript.Contains(id));
                // Keep task-level diagnostics, but never let a missing FailureReason hide an
                // observed normal/signal exit. Use the same evidence as the acting sweep.
                var detail = session?.FailureReason is null && task.FailureReason is { Length: > 0 } taskReason
                    ? taskReason + "; " + classified.Reason : classified.Reason;

                items.Add(new AttentionItemDto(
                    AttentionKind.DeadSession,
                    AlertSeverity.Error,
                    task.Id,
                    task.AgentSessionId,
                    task.AgentId,
                    null,
                    task.Title,
                    $"Still {task.Status} but {what}.",
                    Evidence(detail, digest),
                    session?.EndedAt ?? task.DispatchedAt,
                    cost,
                    [AttentionAction.Retry, AttentionAction.Cancel, AttentionAction.Escalate]));
                continue;
            }

            // 4. NeverStarted — dispatched, past the grace, and the session has written nothing.
            if (task.Status == AgentTaskStatus.Dispatched
                && elapsed is { } age
                && age > NeverStartedGrace
                && !withTranscript.Contains(task.AgentSessionId!.Value))
            {
                items.Add(new AttentionItemDto(
                    AttentionKind.NeverStarted,
                    AlertSeverity.Error,
                    task.Id,
                    task.AgentSessionId,
                    task.AgentId,
                    null,
                    task.Title,
                    $"Dispatched {Duration(age)} ago and the session has written nothing.",
                    Evidence(
                        "The session exists and is not dead, but no transcript entry has ever been "
                        + "ingested for it — the brief may never have reached the composer.",
                        digest),
                    task.DispatchedAt,
                    cost,
                    [AttentionAction.Retry, AttentionAction.Cancel, AttentionAction.Escalate]));
                continue;
            }

            // 4b. CardClosedWhileWorking (CARD-0738). After DeadSession and NeverStarted, which
            // name a task the dispatcher's own sweeps will fail, and before every later arm:
            // the close is the cause the human should read, not the symptom.
            if (task.CardId is Guid closedCardId
                && closedCards.TryGetValue(closedCardId, out var closedCard)
                && (closedCard.CompletedAt ?? closedCard.ArchivedAt) is { } closeAt
                && task.CreatedAt < closeAt)
            {
                var archivedOnly = closedCard.ArchivedAt != null
                    && closedCard.Status is not (CardStatus.Done or CardStatus.Canceled);
                var how = archivedOnly ? "archived" : $"closed ({closedCard.Status})";
                var reason = closedCard.TerminalReason ?? closedCard.ArchivedReason ?? "(no reason recorded)";
                items.Add(new AttentionItemDto(
                    AttentionKind.CardClosedWhileWorking,
                    AlertSeverity.Warning,
                    task.Id,
                    task.AgentSessionId,
                    task.AgentId,
                    null,
                    task.Title,
                    $"Card {closedCard.Identifier} {how} {Duration(now - closeAt)} ago; this task is still {task.Status} and was not stopped.",
                    Evidence(reason, digest),
                    closeAt,
                    cost,
                    [AttentionAction.OpenCard, AttentionAction.OpenDrawer, AttentionAction.Cancel],
                    CardId: closedCard.Id,
                    BoardId: closedCard.BoardId,
                    ConditionKey: $"card-closed:{task.Id:N}"));
                continue;
            }

            // 5. BriefUndelivered — dispatched, past the delivery grace, brief still Pending,
            // session working (CARD-0117 S5). The watchdog deferred this; without a row here the
            // task is silent until Overdue previews the ceiling at 80%.
            if (task.Status == AgentTaskStatus.Dispatched
                && elapsed is { } deliveredAgo
                && deliveredAgo > DeliveryFailTimeout
                && task.AgentSessionId is Guid briefSession
                && briefs.Any(m => m.AgentSessionId == briefSession
                    && (task.DispatchedAt is null || m.CreatedAt >= task.DispatchedAt)
                    && m.Status == QueuedMessageStatus.Pending
                    && m.Body.Contains(DelegationReportFormatter.TaskMarker(task.Id)))
                && await SessionMessageQueueService.IsWorkingAsync(_db, briefSession, ct))
            {
                items.Add(new AttentionItemDto(
                    AttentionKind.BriefUndelivered,
                    AlertSeverity.Warning,
                    task.Id,
                    task.AgentSessionId,
                    task.AgentId,
                    null,
                    task.Title,
                    $"Brief still queued Pending after {Duration(deliveredAgo)}; the session is working.",
                    Evidence(
                        "The delivery watchdog declined to fail this: the brief's own queue row is "
                        + "still Pending and the session is mid-turn. TaskDeadlinePolicy owns the bound "
                        + "(20/90/240 minutes) and does not kill.",
                        digest),
                    task.DispatchedAt is { } at ? at + DeliveryFailTimeout : task.DispatchedAt,
                    cost,
                    [AttentionAction.OpenDrawer, AttentionAction.Retry, AttentionAction.Cancel,
                        AttentionAction.Escalate]));
                continue;
            }

            // 6. ReportUnsettled — marked closing line already in the transcript, task still open
            // (CARD-0288). Before UncorrelatedReport: a token for THIS task is the more
            // explanatory row. No idle gate — the token is the evidence it is not still working.
            if ((task.Status == AgentTaskStatus.Dispatched || task.Status == AgentTaskStatus.Working)
                && task.AgentSessionId is Guid reportSession
                && newestTurnEnds.TryGetValue(reportSession, out var newestEnd)
                && TranscriptKinds.IsReportBoundary(newestEnd.Kind, newestEnd.StopReason)
                && reportTextsBySession.TryGetValue(reportSession, out var reportTexts))
            {
                string? verdict = null;
                foreach (var text in reportTexts)
                {
                    if (!DelegationReportFormatter.TryFindReportToken(task.Id, text, out var found))
                        continue;
                    verdict = found;
                    break;
                }

                if (verdict is not null)
                {
                    items.Add(new AttentionItemDto(
                        AttentionKind.ReportUnsettled,
                        AlertSeverity.Warning,
                        task.Id,
                        task.AgentSessionId,
                        task.AgentId,
                        null,
                        task.Title,
                        $"Finished report is in the transcript; the task is still {task.Status}.",
                        Evidence(
                            $"Marked {verdict} at TurnEnd #{newestEnd.Sequence}. Nothing here settles it — "
                            + "the dispatcher re-hands on the next tick.",
                            digest),
                        newestEnd.CreatedAt,
                        cost,
                        [AttentionAction.OpenDrawer, AttentionAction.Retry, AttentionAction.Cancel]));
                    continue;
                }
            }

            // 7. UnmarkedWaiting — nudged, idle, no report token (CARD-0294). After
            // ReportUnsettled: a token for THIS task is the more explanatory row. No git
            // gate. Mid-turn is not waiting.
            if ((task.Status == AgentTaskStatus.Dispatched || task.Status == AgentTaskStatus.Working)
                && task.ReportNudgedAt is DateTime waitingSince
                && task.AgentSessionId is Guid waitingSession)
            {
                var hasToken = false;
                if (reportTextsBySession.TryGetValue(waitingSession, out var waitingTexts))
                {
                    foreach (var text in waitingTexts)
                    {
                        if (!DelegationReportFormatter.TryFindReportToken(task.Id, text, out _))
                            continue;
                        hasToken = true;
                        break;
                    }
                }

                if (!hasToken
                    && !await SessionMessageQueueService.IsWorkingAsync(_db, waitingSession, ct))
                {
                    var waitAge = now - waitingSince;
                    var blockAfter = Math.Max(0, _delegation.UnmarkedWaitingMinutes);
                    var blockHint = blockAfter > 0
                        ? $"S1 will Block at {blockAfter}m idle if they stay that way."
                        : "The Blocked sweep is disarmed (UnmarkedWaitingMinutes <= 0).";
                    items.Add(new AttentionItemDto(
                        AttentionKind.UnmarkedWaiting,
                        AlertSeverity.Warning,
                        task.Id,
                        task.AgentSessionId,
                        task.AgentId,
                        null,
                        task.Title,
                        "Ended a turn with no closing line; asked once, still idle.",
                        Evidence(
                            $"Nudged {Duration(waitAge)} ago. {blockHint} "
                            + "Do not read Herdr done as finished.",
                            digest),
                        waitingSince,
                        cost,
                        [AttentionAction.OpenDrawer, AttentionAction.Retry, AttentionAction.Cancel]));
                    continue;
                }
            }

            // 8. UncorrelatedReport — it reported, and the report could not be tied back to the task.
            var orphanReport = uncorrelated
                .Where(i => UncorrelatedReportEvidence.IsEvidenceFor(task, i.SessionId, i.CreatedAt))
                .OrderByDescending(i => i.CreatedAt)
                .FirstOrDefault();
            if (orphanReport is not null)
            {
                attachedIncidents.Add(orphanReport.Id);
                items.Add(new AttentionItemDto(
                    AttentionKind.UncorrelatedReport,
                    AlertSeverity.Error,
                    task.Id,
                    task.AgentSessionId,
                    task.AgentId,
                    null,
                    task.Title,
                    "The delegate reported, but the report could not be correlated to this task.",
                    Evidence(orphanReport.Message, digest),
                    orphanReport.CreatedAt,
                    cost,
                    [AttentionAction.Retry, AttentionAction.Cancel, AttentionAction.Escalate]));
                continue;
            }

            // 8b. Overdue, boot episode (CARD-1151 D-3). The deadline verdict is read here, ahead of
            // PastExpectedIdle, ProgressStalled and the generic Overdue row, so nothing generic can
            // hide an unresolved boot episode or its operator escalation. The row is derived from
            // the CURRENT boot facts, never from a persisted Warning event, so a model reply
            // resolves it however many historical warnings remain. The generic Overdue arm below
            // reuses this verdict, so the policy is still evaluated at most once per task.
            var providerWait = _providerWait is null ? null : await _providerWait.CachedAsync(task.Id, ct);
            var deadline = await TaskDeadlinePolicy.EvaluateAsync(new TaskDeadlineStore(_db), task, now, _delegation, ct, providerWait);
            if (_providerWait is not null && task.AgentKind == AgentKind.ClaudeCode && providerWait is null && deadline is not null)
                deadline = deadline with { Summary = deadline.Summary + " " + TaskProviderWaitFacts.Unavailable };
            if (deadline?.Boot is { } boot)
            {
                items.Add(BootStallItem(task, boot, now, digest, cost));
                continue;
            }

            if (await CeilingHoldFacts.DescribeAsync(new CeilingHoldFactsStore(_db), task, now, _delegation, ct) is { } ceilingHold)
            {
                items.Add(new AttentionItemDto(AttentionKind.CeilingHold, AlertSeverity.Warning,
                    task.Id, task.AgentSessionId, task.AgentId, null, task.Title,
                    "Ceiling decision needed; the delegate continues and still consumes capacity.",
                    ceilingHold.Question, ceilingHold.HeldAt, cost,
                    [AttentionAction.OpenDrawer, AttentionAction.Cancel],
                    ConditionKey: $"ceiling-hold:{task.Id:N}:{ceilingHold.EpisodeId:N}"));
                continue;
            }

            if (providerWait is { IsWait: true })
            {
                var last = await TaskDeadlinePolicy.LoadLastEntryAsync(new TaskDeadlineStore(_db), task.AgentSessionId!.Value, ct);
                var phase = last?.Kind == TranscriptKinds.ToolCall ? _delegation.LocalExecutionDeadlineMinutes : _delegation.ModelWaitDeadlineMinutes;
                var ceiling = TaskDeadlinePolicy.CeilingMinutes(_delegation, task.Role);
                var limit = ceiling > 0 && (phase <= 0 || ceiling < phase) ? ceiling : phase;
                items.Add(new AttentionItemDto(AttentionKind.ProviderInputWait, AlertSeverity.Warning,
                    task.Id, task.AgentSessionId, task.AgentId, null, task.Title,
                    "Decision needed: " + providerWait.Diagnosis,
                    $"Observed at {providerWait.CompletedAt:O}. The existing {limit}-minute deadline remains in force. Inspect the current session and choose an authorized answer or cancellation. Antiphon has sent no approval or cancellation key.",
                    providerWait.CompletedAt, cost,
                    [AttentionAction.OpenDrawer, AttentionAction.OpenAgent, AttentionAction.OpenCard],
                    ConditionKey: $"provider-wait:{task.Id:N}"));
                continue;
            }

            // 9. PastExpectedIdle. THE exclusion lives here: a session that is mid-turn is not
            // listed, however far past the estimate it has run. The working verdict is the shared
            // one, and it is asked LAST — only for tasks that already crossed the clock — so the
            // query cost is bounded by the handful of rows that could qualify.
            var threshold = PastExpectedThreshold(task.ExpectedDurationMinutes);
            if (elapsed is { } ran && ran > threshold)
            {
                var working = await SessionMessageQueueService.IsWorkingAsync(
                    _db, task.AgentSessionId!.Value, ct);
                if (!working)
                {
                    items.Add(new AttentionItemDto(
                        AttentionKind.PastExpectedIdle,
                        AlertSeverity.Warning,
                        task.Id,
                        task.AgentSessionId,
                        task.AgentId,
                        null,
                        task.Title,
                        $"Idle at the prompt after {Duration(ran)} against a "
                        + $"{task.ExpectedDurationMinutes}m estimate.",
                        Evidence(
                            "The session is not mid-turn, so it is not still working on this — the "
                            + "usual shape is a delegate that finished and never reported.",
                            digest),
                        task.DispatchedAt!.Value + threshold,
                        cost,
                        [AttentionAction.OpenDrawer, AttentionAction.Retry, AttentionAction.Cancel,
                            AttentionAction.Escalate]));
                    continue;
                }
            }

            // 9. ProgressStalled (CARD-0153) — working, rows still landing, none of them novel.
            // After PastExpectedIdle (which declines the mid-turn case) and before Overdue, so a
            // working session with a stall verdict gets the more explanatory row.
            // CARD-0216 §4 / CARD-0217 S8: the git probe is skipped until StallMinutes have
            // elapsed (a task dispatched a few minutes ago cannot be stalled yet) and is never
            // run for the badge summary. EvaluateAsync itself stays, so summary counts still
            // match a full sweep.
            WorkspaceProgressArm? workspace = null;
            var stallSettings = _delegation.StallDetection;
            if (includeProgressProbe
                && _workspaceProgress is not null
                && RunnerRequestIntent.IsDesktopBinding(task.RunnerId)
                && stallSettings.Enabled
                && stallSettings.StallMinutes > 0
                && task.DispatchedAt is DateTime dispatchedAt
                && now - dispatchedAt >= TimeSpan.FromMinutes(stallSettings.StallMinutes))
            {
                workspace = await _workspaceProgress.ProbeProgressAsync(
                    WorkspacePath.DesktopLaunchDirectory(task), dispatchedAt,
                    task.Workspace == WorkspaceMode.Shared, ct);
            }

            var stall = await TaskProgressPolicy.EvaluateAsync(
                new TaskProgressStore(_db), task, now, _delegation, ct, workspace,
                pendingDelegationCount: task.AgentSessionId is Guid progressSession
                    ? pendingDelegationCounts.GetValueOrDefault(progressSession)
                    : 0);
            if (stall is not null)
            {
                items.Add(new AttentionItemDto(
                    AttentionKind.ProgressStalled,
                    AlertSeverity.Warning,
                    task.Id,
                    task.AgentSessionId,
                    task.AgentId,
                    null,
                    task.Title,
                    stall.Summary,
                    Evidence(stall.FailureReason, digest),
                    stall.LastProgressAt,
                    cost,
                    [AttentionAction.Reply, AttentionAction.Cancel, AttentionAction.OpenDrawer]));
                continue;
            }

            // 10. Overdue — closing on a deadline that will FAIL this task (CARD-0020 S2/S3). It is
            // asked AFTER PastExpectedIdle because that condition owns the idle case and declines
            // the mid-turn one; the deadline that matters for a working session is the phase clock,
            // and the ceiling covers both. Same shared policy the dispatcher's sweep acts on, so a
            // row here is always the failure that is coming, in the same words. A verdict with
            // boot facts never reaches here (8b): since CARD-1151 no clock fails a boot episode,
            // so the BootModelWait kind, which needs those facts, has no arm below.
            if (deadline is not null)
            {
                items.Add(new AttentionItemDto(
                    AttentionKind.Overdue,
                    // Warning, not Error: nothing is broken yet, and at 80% of a 240-minute ceiling
                    // the honest reading is "look at this", not "this has failed".
                    AlertSeverity.Warning,
                    task.Id,
                    task.AgentSessionId,
                    task.AgentId,
                    null,
                    task.Title,
                    deadline.Kind == TaskDeadlinePolicy.DeadlineKind.Ceiling
                        ? (deadline.Breached
                            ? "Past its deadline: a role ceiling decision is due. "
                            : "Closing on the deadline: a role ceiling decision is approaching. ")
                            + $"Working remains counted; unknown observations defer action. {deadline.Summary}"
                        : deadline.Breached
                        ? $"Past its deadline — the next sweep will fail it. {deadline.Summary}"
                        : $"Closing on the deadline that will fail it. {deadline.Summary}",
                    Evidence(
                        deadline.Kind switch
                        {
                            TaskDeadlinePolicy.DeadlineKind.Ceiling =>
                                "A confirmed Working session receives a ceiling hold and remains Working and counted. "
                                + "A confirmed idle session retains the overdue failure path. Unknown observations remain for a decision. "
                                + "No ceiling observation kills or retries a session.",
                            _ =>
                                "The session is mid-turn and the phase it is in has run past its own "
                                + "deadline. Crossing it fails the task; the session is not killed.",
                        },
                        digest),
                    task.DispatchedAt,
                    cost,
                    [AttentionAction.OpenDrawer, AttentionAction.Reply, AttentionAction.Cancel,
                        AttentionAction.Escalate]));
                continue;
            }

            // 11. ChecksSpent — checks ran, the budget is gone, the task is still open.
            if (task.CheckCount > 0 && task.NextCheckAt is null)
            {
                items.Add(new AttentionItemDto(
                    AttentionKind.ChecksSpent,
                    AlertSeverity.Warning,
                    task.Id,
                    task.AgentSessionId,
                    task.AgentId,
                    null,
                    task.Title,
                    $"The check budget ran out after {task.CheckCount} check(s) and the task is "
                    + "still open — nothing is watching it now.",
                    Evidence(
                        "No further check-in is scheduled for this task, so no automatic surface "
                        + "will report on it again.",
                        digest),
                    task.DispatchedAt,
                    cost,
                    [AttentionAction.OpenDrawer, AttentionAction.Retry, AttentionAction.Cancel,
                        AttentionAction.Escalate]));
            }
        }

        return items;
    }

    /// <summary>
    /// Past-expected is <c>max(2 x expected, expected + 30m)</c>. Doubling alone is far too tight at
    /// the small end — a 5-minute estimate would flag at 10 — and the floor is what stops the
    /// condition from being an alarm about optimistic estimates rather than about stuck work.
    /// </summary>
    private static TimeSpan PastExpectedThreshold(int expectedMinutes)
    {
        var expected = TimeSpan.FromMinutes(Math.Max(0, expectedMinutes));
        var doubled = expected + expected;
        var floored = expected + PastExpectedFloor;
        return doubled > floored ? doubled : floored;
    }

    // ---- condition 2: a parked queued message ----------------------------------------------------

    private async Task<List<AttentionItemDto>> BuildDispatchHeldItemsAsync(DateTime now, CancellationToken ct)
    {
        var items = new List<AttentionItemDto>();
        var queued = await _db.AgentTasks.AsNoTracking()
            .Where(t => t.Status == AgentTaskStatus.Queued)
            .ToListAsync(ct);
        if (queued.Count == 0)
            return items;
        var ids = queued.Select(t => t.Id).ToList();
        var admissionFaults = (await _db.AgentTaskAdmissionRetries.AsNoTracking()
            .Where(r => ids.Contains(r.TaskId) && r.TerminalReason != null)
            .ToListAsync(ct)).ToDictionary(r => (r.TaskId, r.Revision));
        var holdIds = queued.Where(task => !AgentTaskRoles.IsSpecialist(task.Role)).Select(task => task.Id).ToList();
        var events = await _db.AgentTaskEvents.AsNoTracking()
            .Where(e => holdIds.Contains(e.AgentTaskId)
                && (e.Type == AgentTaskEventType.Held
                    || e.Type == AgentTaskEventType.HeldAged
                    || e.Type == AgentTaskEventType.Dispatched))
            .Select(e => new { e.AgentTaskId, e.At, e.Id, e.Type, e.Detail })
            .ToListAsync(ct);
        var byTask = events.GroupBy(e => e.AgentTaskId).ToDictionary(g => g.Key, g => g.ToList());
        foreach (var task in queued)
        {
            if (admissionFaults.TryGetValue((task.Id, task.ConcurrencyToken), out var fault))
            {
                items.Add(new AttentionItemDto(AttentionKind.DispatchHeld, AlertSeverity.Error,
                    task.Id, null, task.AgentId, null, task.Title,
                    "Waiting to record the dispatcher failure.", fault.TerminalReason!,
                    fault.FirstFaultAt, null, [AttentionAction.OpenDrawer], task.CardId,
                    ConditionKey: $"dispatch-held:{task.Id:N}"));
                continue;
            }
            if (!byTask.TryGetValue(task.Id, out var rows))
                continue;
            var latest = rows.OrderByDescending(e => e.At).ThenByDescending(e => e.Id).First();
            if (latest.Type is not (AgentTaskEventType.Held or AgentTaskEventType.HeldAged))
                continue;
            var lastHeld = rows
                .Where(e => e.Type == AgentTaskEventType.Held)
                .OrderByDescending(e => e.At).ThenByDescending(e => e.Id)
                .FirstOrDefault();
            if (lastHeld is null)
                continue;
            if (lastHeld.Detail.StartsWith(DispatchHoldDetails.RoutingPinPrefix, StringComparison.Ordinal))
                continue;
            var floor = DateTime.MinValue;
            foreach (var row in rows)
            {
                if (row.Type == AgentTaskEventType.Dispatched && row.At > floor)
                    floor = row.At;
            }

            var firstHeld = rows
                .Where(e => e.Type == AgentTaskEventType.Held && e.At > floor)
                .OrderBy(e => e.At).ThenBy(e => e.Id)
                .FirstOrDefault();
            if (firstHeld is null)
                continue;
            var heldSince = firstHeld.At;
            var age = (now - heldSince).TotalSeconds;
            if (age < _delegation.DispatchHeldWarningSeconds)
                continue;
            var agedCount = rows.Count(e => e.Type == AgentTaskEventType.HeldAged && e.At > floor);
            // CARD-0672 D-3: the same per-class ledger the dispatcher's HeldAged row carries.
            var ledger = DispatchHoldLedger.FromRows(
                rows.Where(e => e.Type == AgentTaskEventType.Held).Select(e => (e.At, e.Detail)), floor, now);
            var severity = age >= _delegation.DispatchHeldErrorSeconds
                ? AlertSeverity.Error
                : AlertSeverity.Warning;
            items.Add(new AttentionItemDto(
                AttentionKind.DispatchHeld,
                severity,
                task.Id,
                null,
                task.AgentId,
                null,
                task.Title,
                $"Queued and held for {(int)age}s; {RemoteWorkspaceReadiness.CurrentDetail(task.Status, task.RemoteWorktreePath, lastHeld.Detail)}",
                $"task={task.Id:N}; created={task.CreatedAt:O}; heldSince={heldSince:O}; escalations={agedCount}; {ledger.Describe()}",
                heldSince,
                null,
                [AttentionAction.OpenDrawer],
                task.CardId,
                ConditionKey: $"dispatch-held:{task.Id:N}",
                HoldClass: ledger.Dominant is null ? null : ledger.DominantName));
        }

        return items;
    }

    private async Task<List<AttentionItemDto>> BuildLandItemsAsync(DateTime now, CancellationToken ct)
    {
        var items = new List<AttentionItemDto>();
        var requests = await _db.AgentTaskLandRequests.AsNoTracking().Where(r => r.IsPending).ToListAsync(ct);
        foreach (var request in requests)
        {
            var age = (now - request.LastProgressAt).TotalSeconds;
            if (request.State != LandRequestState.Held && age < _delegation.LandWarningSeconds) continue;
            // CARD-0672 D-2: a land standing aside for queued dispatches resolves itself within a
            // sweep; it is an attention item only once the yield itself is old.
            if (request.State == LandRequestState.Held
                && request.HoldReasonCode == AgentTaskLandService.LeaseYieldedToDispatchCode
                && (now - (request.HeldSince ?? request.LastProgressAt)).TotalSeconds < _delegation.LandWarningSeconds)
                continue;
            var task = await _db.AgentTasks.AsNoTracking().SingleAsync(t => t.Id == request.TaskId, ct);
            var progress = _landWaits?.Find(request.Id)?.Describe()
                ?? $"no progress for {(int)age}s";
            var item = new AttentionItemDto(request.State == LandRequestState.Held ? AttentionKind.LandHeld : AttentionKind.LandNoProgress,
                age >= _delegation.LandErrorSeconds ? AlertSeverity.Error : AlertSeverity.Warning,
                task.Id, request.ParentSessionId, task.AgentId, null, task.Title,
                $"Land {request.State}; attempt {request.Attempt}; {progress}",
                $"request={request.Id:N}; requested={request.RequestedAt:O}; reason={request.HoldReasonCode}; "
                    + $"holder={request.HoldingTaskId:N} ({request.HoldingTaskStatus}); heldSince={request.HeldSince:O}; {request.HoldDetail}; {request.ReconciliationError}",
                request.HeldSince ?? request.LastProgressAt, null, [AttentionAction.OpenDrawer], task.CardId,
                ConditionKey: $"land:{request.Id:N}:{(request.State == LandRequestState.Held ? "held" : "progress")}",
                LandRequestId: request.Id, HoldingTaskId: request.HoldingTaskId);
            items.Add(item);
        }
        // CARD-0508: the pending-intent snapshot is taken BEFORE the notes, and the notes are
        // matched against it afterwards. Read the other way round, a projection that commits
        // between the two queries is invisible to both — the note query ran too early and the
        // intent query then filters the row out as materialized — and the dispatch condition
        // disappears for that read. Snapshot first, suppress by the note ids this same pass saw.
        var pendingIntents = await _db.AgentTaskDispatchWarningIntents.AsNoTracking()
            .Where(i => i.MaterializedAt == null && i.ReplyTo != AgentTaskReplyTo.None)
            .ToListAsync(ct);
        var notes = await _db.AgentTaskLandNotifications.AsNoTracking().Where(n => !n.IsLegacy && n.ConfirmedAt == null
            && n.State != LandNotificationState.NotRequired
            // CARD-0747: an aged note settled LegacyUnverified is closed, not an unconfirmed receipt.
            && n.State != LandNotificationState.LegacyUnverified).ToListAsync(ct);
        var noteIds = notes.Select(n => n.Id).ToHashSet();
        foreach (var note in notes)
        {
            var age = (now - note.CreatedAt).TotalSeconds;
            var row = note.QueueMessageId is Guid id ? await _db.SessionQueuedMessages.AsNoTracking().SingleOrDefaultAsync(m => m.Id == id, ct) : null;
            var parked = row?.DeliveryAttempts >= Math.Max(1, _supervision.DeliveryVerification.MaxDeliveryAttempts);
            if (age < _delegation.LandWarningSeconds && note.LastErrorCode is null && !parked) continue;
            var task = await _db.AgentTasks.AsNoTracking().SingleAsync(t => t.Id == note.TaskId, ct);
            var busy = note.ParentSessionId is Guid destination && await SessionMessageQueueService.IsWorkingAsync(_db, destination, ct);
            // A note waiting to be enqueued (e.g. behind the caller's in-flight delivery) has no row
            // yet; only a linked row that is gone is missing.
            var state = note.QueueMessageId is null ? "not yet enqueued" : row is null ? "missing queue row" : row.DeliveryAttempts == 0 ? (busy ? "queued; caller busy" : "queued; caller idle") : "attempted; receipt unconfirmed";
            var providerInput = note.Kind == LandNotificationKind.ProviderInputWait;
            var dispatch = note.Kind == LandNotificationKind.DispatchBase;
            var completion = note.Kind == LandNotificationKind.TaskCompletion;
            items.Add(new AttentionItemDto(
                providerInput ? AttentionKind.CallerNoteUndelivered : dispatch ? AttentionKind.DispatchWarningUnconfirmed : AttentionKind.LandOutcomeUnconfirmed,
                age >= _delegation.LandErrorSeconds || note.LastErrorCode is not null || parked ? AlertSeverity.Error : AlertSeverity.Warning,
                task.Id, note.ParentSessionId, task.AgentId, note.QueueMessageId, task.Title,
                providerInput ? $"Provider input decision notification: {note.State}; {state}" : dispatch
                    ? $"Dispatch warning notification: {note.State}; {state}"
                    : completion ? $"Task completion notification: {note.State}; {state}"
                    : $"Land {note.Kind} notification: {note.State}; {state}",
                dispatch
                    ? $"notification={note.Id:N}; destination={note.ParentSessionId:N}; error={note.LastErrorCode}; parked={parked}; {note.Body}"
                    : $"notification={note.Id:N}; request={note.RequestId:N}; destination={note.ParentSessionId:N}; "
                        + $"error={note.LastErrorCode}; parked={parked}; {note.Body}",
                note.CreatedAt, null, [AttentionAction.OpenDrawer], task.CardId,
                ConditionKey: providerInput ? $"provider-wait:{note.Id:N}:receipt" : dispatch ? $"dispatch:{note.Id:N}:receipt" : completion ? $"completion:{note.Id:N}:receipt" : $"land:{note.Id:N}:receipt",
                LandRequestId: dispatch ? null : note.RequestId, LandNotificationId: note.Id));
        }

        // Added after the notes so the richer note row wins the ConditionKey de-duplication below
        // when both halves of one obligation are visible in the same pass.
        foreach (var intent in pendingIntents)
        {
            if (noteIds.Contains(intent.NotificationId))
                continue;
            var age = (now - intent.CreatedAt).TotalSeconds;
            if (age < _delegation.LandWarningSeconds && intent.LastErrorCode is null) continue;
            var task = await _db.AgentTasks.AsNoTracking().SingleAsync(t => t.Id == intent.TaskId, ct);
            items.Add(new AttentionItemDto(
                AttentionKind.DispatchWarningUnconfirmed,
                age >= _delegation.LandErrorSeconds || intent.LastErrorCode is not null
                    ? AlertSeverity.Error : AlertSeverity.Warning,
                task.Id, intent.ParentSessionId, task.AgentId, null, task.Title,
                "Dispatch warning awaiting materialization",
                $"notification={intent.NotificationId:N}; destination={intent.ParentSessionId:N}; error={intent.LastErrorCode}; {intent.Detail}",
                intent.CreatedAt, null, [AttentionAction.OpenDrawer], task.CardId,
                ConditionKey: $"dispatch:{intent.NotificationId:N}:receipt",
                LandRequestId: null, LandNotificationId: null));
        }

        // CARD-1085: one outcome row per task. The newest receipt keeps its identity; receipts=N
        // is the count of that task's unconfirmed outcome receipts, including the newest.
        // Unconfirmed outcomes stay until they confirm (CARD-0467: the row survives the recency
        // window). Historical unverified receipts age out; an unresolved LandRefused does not.
        items = CollapseLandOutcomeReceipts(items);
        items = items
            .GroupBy(i => i.ConditionKey ?? i.Kind + ":" + i.TaskId)
            .Select(g => g.First())
            .ToList();
        // Eligibility stays split. EligibleHistoricalReceiptsAsync omits the receipt group when
        // the newest event's notification is confirmed (SourceEventId matches and ConfirmedAt is
        // set), when task.ReplyTo is None, or when task.Status is Succeeded or Canceled and now
        // minus the newest receipt event's At is at least RecencyWindow (24 hours). That At is
        // AgentTaskEvent.At on the newest LandRequestId-null Landed, AlreadyPresent,
        // LandedWithResidue, or LandingCleanup event. It is not AgentTask.CompletedAt.
        // EligibleHistoricalRefusalsAsync omits a LandRefused when LandRefusalResolvedAsync is
        // true or task.ReplyTo is None. An unresolved LandRefused has no age check.
        // A missing AgentTasks row is omitted. The event scan and the task lookup are separate
        // reads, so a task deleted between them is not a row.
        // AppendHistoricalLandRowsAsync emits one row. When both groups are eligible the
        // representative is refusal.Newest. When only the refusal is eligible the representative
        // is refusal.Newest, the LandRefused event. When only the receipt is eligible the
        // representative is the newest receipt event.
        await AppendHistoricalLandRowsAsync(items, now, ct);
        return items;
    }

    private async Task AppendHistoricalLandRowsAsync(
        List<AttentionItemDto> items, DateTime now, CancellationToken ct)
    {
        var receipts = await EligibleHistoricalReceiptsAsync(now, ct);
        var refusals = await EligibleHistoricalRefusalsAsync(ct);
        foreach (var taskId in receipts.Keys.Union(refusals.Keys).OrderBy(id => id))
        {
            receipts.TryGetValue(taskId, out var receipt);
            refusals.TryGetValue(taskId, out var refusal);
            if (receipt is not null && refusal is not null)
            {
                var folded = await FoldedHistoricalEventsAsync(taskId, refusal.Newest.Id, ct);
                AddHistoricalLandRow(
                    items, refusal.Task, refusal.Newest, receipt.Count + refusal.Count,
                    FoldHistoricalEvidence(receipt.Count + refusal.Count, folded));
                continue;
            }

            var only = refusal ?? receipt!;
            AddHistoricalLandRow(items, only.Task, only.Newest, only.Count);
        }
    }

    private async Task<Dictionary<Guid, EligibleHistoricalGroup>> EligibleHistoricalReceiptsAsync(
        DateTime now, CancellationToken ct)
    {
        var result = new Dictionary<Guid, EligibleHistoricalGroup>();
        foreach (var group in await LoadHistoricalLandGroupsAsync(ct, HistoricalReceiptEventTypes))
        {
            var source = group.Newest;
            if (await LegacyReceiptConfirmedAsync(source, ct)) continue;
            var task = await _db.AgentTasks.AsNoTracking()
                .SingleOrDefaultAsync(t => t.Id == source.AgentTaskId, ct);
            if (task is null) continue;
            if (task.ReplyTo == AgentTaskReplyTo.None) continue;
            // No new delivery obligation. source is the newest receipt event in this group
            // (OrderByDescending At). The comparison is now - source.At against RecencyWindow
            // (24 hours), and only after status is already Succeeded or Canceled.
            if (task.Status is AgentTaskStatus.Succeeded or AgentTaskStatus.Canceled
                && now - source.At >= RecencyWindow)
                continue;
            result[task.Id] = new EligibleHistoricalGroup(task, group.Count, source);
        }

        return result;
    }

    /// <summary>
    /// Task success is not publication. A historical LandRefused is omitted when ReplyTo is
    /// None, or when its own notification is confirmed, a later outcome receipt for the task is
    /// confirmed, or a later event records publication Landed or AlreadyPresent. It has no age
    /// check.
    /// </summary>
    private async Task<Dictionary<Guid, EligibleHistoricalGroup>> EligibleHistoricalRefusalsAsync(
        CancellationToken ct)
    {
        var result = new Dictionary<Guid, EligibleHistoricalGroup>();
        foreach (var group in await LoadHistoricalLandGroupsAsync(ct, AgentTaskEventType.LandRefused))
        {
            var source = group.Newest;
            if (await LandRefusalResolvedAsync(source, ct)) continue;
            var task = await _db.AgentTasks.AsNoTracking()
                .SingleOrDefaultAsync(t => t.Id == source.AgentTaskId, ct);
            if (task is null) continue;
            if (task.ReplyTo == AgentTaskReplyTo.None) continue;
            result[task.Id] = new EligibleHistoricalGroup(task, group.Count, source);
        }

        return result;
    }

    private async Task<List<AgentTaskEvent>> FoldedHistoricalEventsAsync(
        Guid taskId, Guid representativeId, CancellationToken ct)
    {
        var typeList = HistoricalReceiptEventTypes.Append(AgentTaskEventType.LandRefused).ToArray();
        var events = await _db.AgentTaskEvents.AsNoTracking()
            .Where(e => e.AgentTaskId == taskId && e.LandRequestId == null && typeList.Contains(e.Type))
            .ToListAsync(ct);
        return events
            .Where(e => e.Id != representativeId)
            .OrderByDescending(e => e.At)
            .ThenByDescending(e => e.Id)
            .ToList();
    }

    private static string FoldHistoricalEvidence(int count, IReadOnlyList<AgentTaskEvent> others)
    {
        var summary = HistoricalReceiptSentence(count);
        if (others.Count == 0)
            return summary;

        var shown = others.Take(RecentIncidentVisibleLines).ToList();
        var hidden = others.Count - shown.Count;
        var lines = string.Join("\n", shown.Select(e => Excerpt(e.Detail)));
        if (hidden > 0)
            lines = string.IsNullOrEmpty(lines) ? $"{hidden} more" : lines + $"\n{hidden} more";
        return string.IsNullOrEmpty(lines) ? summary : summary + "\n" + lines;
    }

    private static string HistoricalReceiptSentence(int count) =>
        $"Historical routing/receipt is unknown; no new message is inferred or replayed. receipts={count}.";

    private async Task<List<HistoricalLandGroup>> LoadHistoricalLandGroupsAsync(
        CancellationToken ct, params AgentTaskEventType[] types)
    {
        var typeList = types.ToArray();
        var rows = await _db.AgentTaskEvents.AsNoTracking()
            .Where(e => e.LandRequestId == null && typeList.Contains(e.Type))
            .GroupBy(e => e.AgentTaskId)
            .Select(g => new { Count = g.Count(), Newest = g.OrderByDescending(e => e.At).First() })
            .ToListAsync(ct);
        return rows.Select(g => new HistoricalLandGroup(g.Count, g.Newest)).ToList();
    }

    /// <summary>The acknowledgment this projection already used: a notification sourced from the event was confirmed.</summary>
    private Task<bool> LegacyReceiptConfirmedAsync(AgentTaskEvent source, CancellationToken ct) =>
        _db.AgentTaskLandNotifications.AnyAsync(n => n.SourceEventId == source.Id && n.ConfirmedAt != null, ct);

    /// <summary>
    /// Resolved when that acknowledgment covers the refusal, a later outcome receipt for the task
    /// is confirmed, or a later event records publication Landed or AlreadyPresent.
    /// </summary>
    private async Task<bool> LandRefusalResolvedAsync(AgentTaskEvent source, CancellationToken ct)
    {
        if (await LegacyReceiptConfirmedAsync(source, ct))
            return true;
        if (await _db.AgentTaskEvents.AnyAsync(e =>
                e.AgentTaskId == source.AgentTaskId
                && e.At > source.At
                && (e.LandingPublication == LandPublicationOutcome.Landed
                    || e.LandingPublication == LandPublicationOutcome.AlreadyPresent), ct))
            return true;
        return await _db.AgentTaskLandNotifications.AnyAsync(n =>
            n.TaskId == source.AgentTaskId
            && n.ConfirmedAt != null
            && n.Kind == LandNotificationKind.Outcome
            && n.SourceEventId != source.Id
            && _db.AgentTaskEvents.Any(e => e.Id == n.SourceEventId && e.At > source.At), ct);
    }

    private static void AddHistoricalLandRow(
        List<AttentionItemDto> items, AgentTask task, AgentTaskEvent source, int count, string? evidence = null)
    {
        items.Add(new AttentionItemDto(AttentionKind.LandLegacyUnverified, AlertSeverity.Info, task.Id, null, task.AgentId, null,
            task.Title, "Historical Land receipt: LegacyUnverified",
            evidence ?? HistoricalReceiptSentence(count),
            source.At, null, [AttentionAction.OpenDrawer], task.CardId, ConditionKey: $"legacy-land:{source.Id:N}"));
    }

    private sealed record HistoricalLandGroup(int Count, AgentTaskEvent Newest);

    private sealed record EligibleHistoricalGroup(AgentTask Task, int Count, AgentTaskEvent Newest);

    private static List<AttentionItemDto> CollapseLandOutcomeReceipts(List<AttentionItemDto> items)
    {
        var outcomes = items.Where(i => i.Kind == AttentionKind.LandOutcomeUnconfirmed).ToList();
        if (outcomes.Count == 0)
            return items;

        var rest = items.Where(i => i.Kind != AttentionKind.LandOutcomeUnconfirmed).ToList();
        foreach (var group in outcomes.GroupBy(i => i.TaskId))
        {
            var ordered = group
                .OrderByDescending(i => i.SinceUtc ?? DateTime.MinValue)
                .ThenByDescending(i => i.LandNotificationId)
                .ToList();
            var newest = ordered[0];
            var severity = ordered.Max(i => i.Severity);
            rest.Add(newest with
            {
                Severity = severity,
                Evidence = $"receipts={ordered.Count}\n{newest.Evidence}",
            });
        }

        return rest;
    }

    private async Task<(List<AttentionItemDto> Items, int Total, bool Truncated, int NextSkip)> BuildParkedMessageItemsAsync(
        int skip, int limit, CancellationToken ct)
    {
        var items = new List<AttentionItemDto>();
        skip = Math.Max(0, skip);
        limit = Math.Clamp(limit <= 0 ? SessionMessageQueueService.PendingNotePageDefault : limit,
            1, SessionMessageQueueService.PendingNotePageMax);

        // Parking is NOT a status (CARD-0055): a message is parked when it is still Pending and has
        // spent its attempts. The cap is READ from supervision settings — this feature adds nothing
        // to that file — so the view and the queue can never disagree about what parked means.
        var maxAttempts = Math.Max(1, _supervision.DeliveryVerification.MaxDeliveryAttempts);
        var eligible = from m in _db.SessionQueuedMessages.AsNoTracking()
            join session in _db.AgentSessions.AsNoTracking() on m.AgentSessionId equals session.Id
            where (m.Status == QueuedMessageStatus.Pending && m.DeliveryAttempts >= maxAttempts && m.SourceLandNotificationId == null)
                || (m.Status == QueuedMessageStatus.Sent && m.DeliveryVerdict == null && m.DeliveryAttempts > 0)
                // A canceled rules read closes its key permanently. Keep an actionable notice
                // for its current generation rather than silently leaving ordinary input held.
                || (m.Status == QueuedMessageStatus.Canceled && m.RulesRefreshKey != null
                    && m.RulesAcknowledgedAt == null && m.RulesCoveredByMessageId == null
                    && session.AgentKind == AgentKind.Grok && session.GrokRulesGeneration != null
                    && (session.GrokRulesState == GrokRulesState.Pending || session.GrokRulesState == GrokRulesState.Failed)
                    && m.RulesReceiptJson != null
                    && EF.Functions.JsonContains(m.RulesReceiptJson,
                        "{\"Generation\":\"" + session.GrokRulesGeneration.Value.ToString() + "\"}"))
            select new { Message = m, Generation = session.GrokRulesGeneration };
        var total = await eligible.CountAsync(ct);
        var parked = await eligible
            .OrderBy(m => m.Message.AgentSessionId).ThenBy(m => m.Message.Sequence).ThenBy(m => m.Message.Id)
            .Skip(skip).Take(limit)
            .Select(row => new
            {
                row.Message.Id, row.Message.AgentSessionId, row.Message.Body, row.Message.Origin, row.Message.CreatedAt,
                row.Message.DeliveryAttempts, row.Message.LastDeliveryStartedAt, row.Generation,
                AbandonedRules = row.Message.Status == QueuedMessageStatus.Canceled,
                Unconfirmed = row.Message.Status == QueuedMessageStatus.Sent,
            })
            .ToListAsync(ct);
        if (parked.Count == 0)
            return (items, total, false, skip);

        var sessionIds = parked.Select(m => m.AgentSessionId).Distinct().ToList();
        var owners = await ResolveSessionOwnersAsync(sessionIds, ct);

        var channelBound = (await _db.ChatChannels.AsNoTracking()
                .Where(c => c.AgentId != null)
                .Select(c => c.AgentId!.Value)
                .Distinct()
                .ToListAsync(ct))
            .ToHashSet();

        foreach (var message in parked)
        {
            var owner = owners.GetValueOrDefault(message.AgentSessionId);
            var agentId = owner?.AgentId;
            var agentName = owner?.AgentName;

            // Critical when the agent is channel-bound: a parked channel reply is not a stalled
            // delivery, it is a person on the other end of a line that has gone dead.
            var bound = agentId is Guid id && channelBound.Contains(id);
            if (message.AbandonedRules)
            {
                items.Add(new AttentionItemDto(
                    AttentionKind.ParkedMessage, AlertSeverity.Error, null, message.AgentSessionId,
                    agentId, message.Id, $"Abandoned Grok rules for {agentName ?? $"session {message.AgentSessionId:N}"}",
                    "This rules generation remains closed. Use a fresh start: POST /api/agents/{id}/start with fresh=true. "
                        + "A rules refresh or late prompt does not reopen this abandoned read. No input was sent.",
                    $"generation={message.Generation:N}; message={message.Id:D}\n{Excerpt(message.Body)}",
                    message.LastDeliveryStartedAt ?? message.CreatedAt, null, [AttentionAction.OpenAgent]));
                continue;
            }
            items.Add(new AttentionItemDto(
                AttentionKind.ParkedMessage,
                bound ? AlertSeverity.Critical : AlertSeverity.Error,
                null,
                message.AgentSessionId,
                agentId,
                message.Id,
                $"{(message.Unconfirmed ? "Unconfirmed delivery" : "Parked message")} to {agentName ?? $"session {message.AgentSessionId.ToString("N")[..8]}"}",
                message.Unconfirmed
                    ? $"Sent, delivery unconfirmed after {message.DeliveryAttempts} attempt(s). Standing-session switching is blocked. "
                      + "An operator may abandon this message; it may already have been delivered and cannot be recalled."
                    : $"{message.Origin} message parked after {message.DeliveryAttempts} delivery "
                + $"attempt(s) — nothing will retry it."
                + (bound ? " This agent is channel-bound: someone is waiting on a reply." : string.Empty),
                Excerpt(message.Body),
                message.LastDeliveryStartedAt ?? message.CreatedAt,
                null,
                message.Unconfirmed ? [AttentionAction.OpenAgent, AttentionAction.AbandonMessage]
                    : [AttentionAction.SendNow, AttentionAction.CancelMessage]));
        }

        var next = skip + parked.Count;
        return (items, total, next < total, next);
    }

    private async Task<List<AttentionItemDto>> BuildPendingNotesAgedItemsAsync(DateTime now, CancellationToken ct)
    {
        var items = new List<AttentionItemDto>();
        var ageSeconds = _supervision.DeliveryVerification.PendingNoteAlertAgeSeconds;
        var minimum = _supervision.DeliveryVerification.PendingNoteAlertMinimumCount;
        if (ageSeconds <= 0 || minimum <= 0) return items;
        var cutoff = now - TimeSpan.FromSeconds(ageSeconds);
        var pending = await (
            from message in _db.SessionQueuedMessages.AsNoTracking()
            join session in _db.AgentSessions.AsNoTracking() on message.AgentSessionId equals session.Id
            where message.Status == QueuedMessageStatus.Pending
                && message.WithholdCount > 0
                && message.DeliveryAttempts == 0
                && message.FirstWithheldAt != null
                && message.FirstWithheldAt < cutoff
                && session.Status != SessionStatus.Stopped
                && session.Status != SessionStatus.Failed
            select new { message.Id, message.AgentSessionId, FirstWithheldAt = message.FirstWithheldAt!.Value })
            .ToListAsync(ct);
        if (pending.Count == 0) return items;

        var owners = await ResolveSessionOwnersAsync(pending.Select(m => m.AgentSessionId).Distinct().ToList(), ct);
        foreach (var group in pending.GroupBy(m => m.AgentSessionId))
        {
            if (group.Count() < minimum) continue;
            var oldest = group.OrderBy(m => m.FirstWithheldAt).ThenBy(m => m.Id).First();
            var owner = owners.GetValueOrDefault(group.Key);
            var name = owner?.AgentName ?? $"session {group.Key.ToString("N")[..8]}";
            items.Add(new AttentionItemDto(
                AttentionKind.PendingNotesAged,
                AlertSeverity.Warning,
                null,
                group.Key,
                owner?.AgentId,
                oldest.Id,
                $"{group.Count()} pending note(s) withheld from {name} for over {ageSeconds}s",
                $"{group.Count()} unacknowledged pending note(s) older than {ageSeconds}s are still withheld.",
                "The session queue names the withhold. Detection only; nothing was flushed or sent.",
                oldest.FirstWithheldAt,
                null,
                [AttentionAction.OpenDrawer],
                ConditionKey: $"pending-notes-aged:{group.Key:N}"));
        }
        return items;
    }

    // ---- CARD-0267: aging undelivered caller-session notes --------------------------------------

    internal static async Task<List<AttentionItemDto>> BuildUnreadReportItemsAsync(
        AppDbContext db, DateTime now, CancellationToken ct)
    {
        var groups = await CallerWakeStore.OwedReports(db, now - CallerWakeService.ReportInterval)
            .GroupBy(t => t.ParentSessionId!.Value)
            .Select(g => new { SessionId = g.Key, Count = g.Count(), Oldest = g.Min(t => t.CompletedAt) })
            .ToListAsync(ct);
        return groups.Select(g => new AttentionItemDto(
            AttentionKind.CallerNoteUndelivered, AlertSeverity.Warning, null, g.SessionId, null, null,
            "Unread delegate reports", $"Overdue delegate reports for this caller: {g.Count}.",
            "The caller can read the reports with authenticated delegate status. Queue receipts are tracked separately.",
            g.Oldest, null, [AttentionAction.OpenDrawer], ConditionKey: $"caller-reports:{g.SessionId:N}")).ToList();
    }

    private async Task<List<AttentionItemDto>> BuildCallerNoteUndeliveredItemsAsync(
        DateTime now, CancellationToken ct)
    {
        var items = new List<AttentionItemDto>();
        var cutoff = now - DeliveryFailTimeout;

        // Narrow Pending-origin lookup: IX_SessionQueuedMessages_OpenChannelCorrelations begins
        // with Origin, Status. Do not call IsWorkingAsync — the signal is that the note has not
        // arrived, not a claim about why. Parked notes stay eligible; ParkedMessage is the more
        // specific delivery-failure diagnosis for the same row.
        var candidates = await _db.SessionQueuedMessages.AsNoTracking()
            .Where(m => m.Status == QueuedMessageStatus.Pending
                && m.SourceLandNotificationId == null
                && (m.Origin == QueuedMessageOrigin.Delegation
                    || m.Origin == QueuedMessageOrigin.Check)
                && m.CreatedAt < cutoff)
            .Select(m => new
            {
                m.Id, m.AgentSessionId, m.Origin, m.SourceTaskId, m.ConversationKey, m.CreatedAt,
            })
            .ToListAsync(ct);
        if (candidates.Count == 0)
            return items;

        var messageTaskIds = new Dictionary<Guid, Guid>();
        foreach (var message in candidates)
        {
            if (message.SourceTaskId is Guid sourced)
            {
                messageTaskIds[message.Id] = sourced;
                continue;
            }

            if (message.Origin == QueuedMessageOrigin.Check
                && AgentTaskCheckService.TryParseCheckConversationKey(
                    message.ConversationKey, out var parsed))
            {
                messageTaskIds[message.Id] = parsed;
            }
        }

        var taskIds = messageTaskIds.Values.Distinct().ToList();
        if (taskIds.Count == 0)
            return items;

        var tasks = await _db.AgentTasks.AsNoTracking()
            .Where(t => taskIds.Contains(t.Id))
            .Select(t => new { t.Id, t.Title, t.ReplyTo, t.ParentSessionId, t.AgentId })
            .ToDictionaryAsync(t => t.Id, ct);

        foreach (var message in candidates)
        {
            if (!messageTaskIds.TryGetValue(message.Id, out var taskId))
                continue;
            if (!tasks.TryGetValue(taskId, out var task))
                continue;
            if (task.ReplyTo != AgentTaskReplyTo.Session)
                continue;
            if (task.ParentSessionId is not Guid parent || parent != message.AgentSessionId)
                continue;

            var age = now - message.CreatedAt;
            var sessionShort = message.AgentSessionId.ToString("N")[..8];
            items.Add(new AttentionItemDto(
                AttentionKind.CallerNoteUndelivered,
                AlertSeverity.Warning,
                task.Id,
                message.AgentSessionId,
                task.AgentId,
                message.Id,
                task.Title,
                $"{message.Origin} note still Pending on caller session {sessionShort} after {Duration(age)}.",
                Evidence(
                    "The caller-session note is still Pending past the shared delivery grace. "
                    + "Detection only: silence is not evidence the delegate is still running.",
                    check: null),
                message.CreatedAt,
                null,
                [AttentionAction.OpenDrawer]));
        }

        return items;
    }

    // ---- CARD-0287: cardless Details-only start still idle --------------------------------------

    /// <summary>
    /// Current cardless interactive sessions that launched without a prompt while Details is
    /// standing-job metadata. Detection only — nothing here types Details or queues a message.
    /// The CARD-0283 Information log in <c>AgentControlService</c> remains the launch-time
    /// forensic; this row is the caller-visible, self-clearing projection of the same fact.
    /// </summary>
    private async Task<List<AttentionItemDto>> BuildCardlessDetailsNoPromptItemsAsync(
        DateTime now, CancellationToken ct)
    {
        var items = new List<AttentionItemDto>();
        var cutoff = now - CardlessDetailsPromptGrace;

        // Fresh interactive launch shape only: StartInteractiveSessionAsync stamps CreatedAt and
        // StartedAt from one now and always records a composition (empty string is meaningful).
        // Resume restamps only StartedAt; Herdr attach leaves the composed stamp null.
        var candidates = await _db.AgentSessions.AsNoTracking()
            .Where(s => s.Status == SessionStatus.Running
                && s.CardId == null
                && s.StartedAt < cutoff
                && s.CreatedAt == s.StartedAt
                && s.ComposedBundleStamp != null)
            .Select(s => new { s.Id, s.StartedAt })
            .ToListAsync(ct);
        if (candidates.Count == 0)
            return items;

        var sessionIds = candidates.Select(s => s.Id).ToList();
        var keys = sessionIds.Select(id => id.ToString("D")).ToList();

        var standing = await _db.Agents.AsNoTracking()
            .Where(a => a.PersistentSessionId != null && keys.Contains(a.PersistentSessionId))
            .Select(a => new { a.Id, a.Name, a.PersistentSessionId, a.Details })
            .ToListAsync(ct);

        var owners = new Dictionary<Guid, (Guid AgentId, string AgentName, string Details)>();
        foreach (var agent in standing)
        {
            // Whitespace is not a standing job; apply the same semantics as the launch log.
            if (string.IsNullOrWhiteSpace(agent.Details))
                continue;
            if (!Guid.TryParse(agent.PersistentSessionId, out var sessionId))
                continue;
            owners.TryAdd(sessionId, (agent.Id, agent.Name, agent.Details));
        }

        if (owners.Count == 0)
            return items;

        var ownedIds = owners.Keys.ToList();

        var withTranscript = (await _db.TranscriptEntries.AsNoTracking()
                .Where(e => ownedIds.Contains(e.AgentSessionId))
                .Select(e => e.AgentSessionId)
                .Distinct()
                .ToListAsync(ct))
            .ToHashSet();

        var withUiQueue = (await _db.SessionQueuedMessages.AsNoTracking()
                .Where(m => ownedIds.Contains(m.AgentSessionId)
                    && m.Origin == QueuedMessageOrigin.Ui)
                .Select(m => m.AgentSessionId)
                .Distinct()
                .ToListAsync(ct))
            .ToHashSet();

        foreach (var session in candidates)
        {
            if (!owners.TryGetValue(session.Id, out var owner))
                continue;
            if (withTranscript.Contains(session.Id) || withUiQueue.Contains(session.Id))
                continue;

            var age = now - session.StartedAt;
            items.Add(new AttentionItemDto(
                AttentionKind.CardlessDetailsNoPrompt,
                AlertSeverity.Warning,
                null,
                session.Id,
                owner.AgentId,
                null,
                owner.AgentName,
                $"Cardless start still idle after {Duration(age)} because Details was not sent as a prompt.",
                Evidence(
                    "Current Details: "
                    + Excerpt(owner.Details)
                    + ". No transcript entries and no UI start or message queue row. "
                    + "Details is standing-job metadata, not a first prompt. "
                    + "Send a session message now, or pass StartAgentRequest.Prompt on a future cardless start.",
                    check: null),
                session.StartedAt,
                null,
                [AttentionAction.OpenAgent]));
        }

        return items;
    }

    // ---- condition 9: recent Error-or-worse incidents, grouped ----------------------------------

    private async Task<List<AttentionItemDto>> BuildStandingContinuityItemsAsync(CancellationToken ct)
    {
        var holds = await _db.AgentSupervisionStates.AsNoTracking().Include(s => s.Agent)
            .Where(s => s.ContinuityHeldAt != null).ToListAsync(ct);
        return holds.Select(s => new AttentionItemDto(AttentionKind.StandingContinuityDecision, AlertSeverity.Error,
            null, s.ContinuitySessionId, s.AgentId, null, s.Agent?.Name ?? s.AgentId.ToString("D"),
            Antiphon.Server.Application.Core.StandingContinuityText.Headline(s.ContinuityReason), s.ContinuityEvidence ?? "Inspect the selected conversation.",
            s.ContinuityHeldAt!.Value, null, s.ContinuitySessionId is null ? [AttentionAction.OpenAgent]
                : [AttentionAction.OpenAgent, AttentionAction.OpenDrawer])).ToList();
    }

    private async Task<List<AttentionItemDto>> BuildHerdrSupervisionHeldItemsAsync(CancellationToken ct)
    {
        var holds = await _db.AgentSupervisionStates.AsNoTracking().Include(s => s.Agent)
            .Where(s => s.HerdrFailureHeldAt != null).ToListAsync(ct);
        var items = new List<AttentionItemDto>();
        foreach (var state in holds)
        {
            var name = state.Agent?.Name ?? state.AgentId.ToString("D");
            var headline = _herdr.HeldHeadline(name, state, _supervision.HerdrFailureLimit);
            var evidence = await _db.AgentIncidents.AsNoTracking()
                .Where(i => i.AgentId == state.AgentId && i.Kind == AgentIncidentKind.HerdrSupervisionHeld
                    && i.CreatedAt >= state.HerdrFailureHeldAt)
                .OrderByDescending(i => i.CreatedAt).Select(i => i.Message).FirstOrDefaultAsync(ct);
            items.Add(new AttentionItemDto(AttentionKind.HerdrSupervisionHeld, AlertSeverity.Error,
                null, state.LastHerdrObservedSessionId, state.AgentId, null, name, headline,
                evidence ?? headline, state.HerdrFailureHeldAt!.Value, null,
                state.LastHerdrObservedSessionId is null ? [AttentionAction.OpenAgent]
                    : [AttentionAction.OpenAgent, AttentionAction.OpenDrawer]));
        }
        return items;
    }

    private async Task<List<AttentionItemDto>> BuildRecentIncidentItemsAsync(
        DateTime since, HashSet<Guid> attachedIncidents, CancellationToken ct)
    {
        var items = new List<AttentionItemDto>();
        var resumeNotes = StandingResumeNote.CurrentUnresolved(_db);

        var recent = await _db.AgentIncidents.AsNoTracking()
            .Where(i => i.Severity >= AlertSeverity.Error
                && (i.CreatedAt >= since || i.FailureReason == StandingResumeNote.RefusalReason)
                && i.Kind != AgentIncidentKind.HerdrSupervisionHeld
                && i.Kind != AgentIncidentKind.StandingSpecialistHealth
                && i.Kind != AgentIncidentKind.StandingContinuityHeld)
            // Keep the append-only incident, but stop saying an attempt is held once
            // its episode is resolved. A different remaining attempt still needs attention.
            .Where(i => i.Kind != AgentIncidentKind.DeliveryTransportFailed
                || i.FailureReason != "input-delivery-unknown"
                || _db.SessionQueuedMessages.Any(m => m.AgentSessionId == i.SessionId
                    && m.Status == QueuedMessageStatus.Sent && m.DeliveryVerdict == null
                    && m.DeliveryAttempts > 0 && m.MaintenanceKind == RemoteControlMaintenanceKind.None
                    && (m.LastDeliveryStartedAt ?? m.SentAt ?? m.CreatedAt) <= i.CreatedAt))
            .Where(i => i.FailureReason != StandingResumeNote.RefusalReason
                || resumeNotes.Any(m => m.AgentSessionId == i.SessionId && m.Id == i.Id))
            .Select(i => new
            {
                i.Id, i.AgentId, i.SessionId, i.Kind, i.Severity, i.Message, i.CreatedAt, i.FailureReason,
                TaskId = i.FailureReason == StandingResumeNote.RefusalReason ? null
                    : _db.AgentTasks.Where(t => i.SessionId != null && t.AgentSessionId == i.SessionId
                        && t.CreatedAt <= i.CreatedAt)
                    .OrderByDescending(t => t.CreatedAt).Select(t => (Guid?)t.Id).FirstOrDefault()
            })
            .ToListAsync(ct);

        var fresh = recent.Where(i => !attachedIncidents.Contains(i.Id)).ToList();
        if (fresh.Count == 0)
            return items;

        // CARD-0324: a later registry-path Grok ready launch closes the sign-in episode.
        var signIn = fresh
            .Where(i => i.Kind == AgentIncidentKind.ProviderSignInRequired)
            .ToList();
        if (signIn.Count > 0)
        {
            var closed = new HashSet<Guid>();
            foreach (var row in signIn)
            {
                if (await GrokSignInIncident.IsClosedAsync(new ProviderSignInIncidentStore(_db), row.CreatedAt, ct))
                    closed.Add(row.Id);
            }

            if (closed.Count > 0)
            {
                fresh = fresh.Where(i => !closed.Contains(i.Id)).ToList();
                if (fresh.Count == 0)
                    return items;
            }
        }

        var agentIds = fresh.Where(i => i.AgentId != null).Select(i => i.AgentId!.Value).Distinct().ToList();
        var agentNames = agentIds.Count == 0
            ? new Dictionary<Guid, string>()
            : await _db.Agents.AsNoTracking()
                .Where(a => agentIds.Contains(a.Id))
                .Select(a => new { a.Id, a.Name })
                .ToDictionaryAsync(a => a.Id, a => a.Name, ct);

        // Grouped per agent AND per kind. Per agent alone was the plan's word, but it would fold
        // DeliveryVerificationFailed into DeliveryTransportFailed on the same agent and lose the
        // diagnosis; per (agent, kind) collapsed 107 live rows into 4 without merging two different
        // problems into one line (measured 2026-08-17).
        foreach (var group in fresh.GroupBy(i => (i.AgentId, i.Kind,
                     ResumeNoteId: i.FailureReason == StandingResumeNote.RefusalReason ? (Guid?)i.Id : null)))
        {
            var newest = group.OrderByDescending(i => i.CreatedAt).First();
            var oldest = group.Min(i => i.CreatedAt);
            var severity = group.Max(i => i.Severity);
            var name = group.Key.AgentId is Guid agentId
                ? agentNames.GetValueOrDefault(agentId) ?? agentId.ToString("N")[..8]
                : $"session {newest.SessionId?.ToString("N")[..8] ?? "unknown"}";

            var newestFirst = group.OrderByDescending(i => i.CreatedAt).ToList();
            var shown = newestFirst.Take(RecentIncidentVisibleLines).ToList();
            var hidden = newestFirst.Count - shown.Count;
            var evidence = string.Join("\n", shown.Select(i => Excerpt(i.Message)));
            if (hidden > 0)
                evidence = string.IsNullOrEmpty(evidence) ? $"{hidden} more" : evidence + $"\n{hidden} more";

            items.Add(new AttentionItemDto(
                AttentionKind.RecentCriticalIncident,
                severity,
                newest.TaskId,
                newest.SessionId,
                group.Key.AgentId,
                group.Key.ResumeNoteId,
                name,
                group.Key.ResumeNoteId is not null
                    ? "Standing Claude resume receipt is blocked."
                    : group.Count() == 1
                    ? $"{severity} {group.Key.Kind} in the last 24h."
                    : $"{group.Count()} x {severity} {group.Key.Kind} in the last 24h, most recently "
                      + $"{Duration(_timeProvider.GetUtcNow().UtcDateTime - newest.CreatedAt)} ago.",
                evidence,
                oldest,
                null,
                [AttentionAction.OpenAgent]));
        }

        return items;
    }

    // ---- inbound the AppHost never consumed (CARD-0245 S2) --------------------------------

    private async Task<List<AttentionItemDto>> BuildInboundUnconsumedItemsAsync(
        DateTime since, CancellationToken ct)
    {
        var sinceOffset = new DateTimeOffset(DateTime.SpecifyKind(since, DateTimeKind.Utc));
        var rows = await _db.ChannelIngressIncidents.AsNoTracking()
            .Where(i => i.DetectedAt >= sinceOffset)
            .ToListAsync(ct);
        if (rows.Count == 0)
            return [];

        var keys = rows.Select(r => (r.Provider, r.ConversationId)).Distinct().ToList();
        var channels = await _db.ChatChannels.AsNoTracking()
            .Where(c => c.Enabled)
            .Select(c => new { c.Provider, c.ExternalId, c.AgentId, c.Title })
            .ToListAsync(ct);
        var bound = channels
            .Where(c => keys.Any(k => k.Provider == c.Provider && k.ConversationId == c.ExternalId))
            .GroupBy(c => (c.Provider, c.ExternalId))
            .ToDictionary(g => g.Key, g => g.First());

        return rows.Select(row =>
        {
            bound.TryGetValue((row.Provider, row.ConversationId), out var channel);
            var title = channel?.Title ?? $"{row.Provider}:{row.ConversationId}";
            var ack = row.Acknowledged
                ? "Acknowledged to the chat."
                : (row.AcknowledgementError ?? "Acknowledgement not yet delivered.");
            return new AttentionItemDto(
                AttentionKind.InboundUnconsumed,
                AlertSeverity.Critical,
                null,
                null,
                channel?.AgentId,
                null,
                title,
                $"Inbound {row.Provider} message unconsumed for {Duration(_timeProvider.GetUtcNow() - row.FirstSeenAt)}; queued at {row.Topic}/{row.Partition}:{row.Offset}.",
                $"message {row.OriginalMessageId}. first seen {row.FirstSeenAt:o}. {ack}"
                    + (string.IsNullOrWhiteSpace(row.AppHostHealth) ? "" : $" AppHost health: {row.AppHostHealth}."),
                row.FirstSeenAt.UtcDateTime,
                null,
                channel?.AgentId is Guid ? [AttentionAction.OpenAgent] : Array.Empty<AttentionAction>());
        }).ToList();
    }

    // ---- counted until heard: a never-dispatched failure whose reminder is still armed -----------

    private List<AttentionItemDto> BuildFailureUnacknowledgedItems(
        IReadOnlyList<AgentTask> unacknowledged,
        IReadOnlyDictionary<Guid, decimal> costs,
        IReadOnlyDictionary<Guid, CheckExplanation> checkDigests)
    {
        var max = Math.Max(1, _delegation.CheckMaxCount);
        return unacknowledged.Select(task =>
        {
            var session = task.ParentSessionId is Guid parent
                ? DelegationReportFormatter.Short(parent)
                : "none";
            return new AttentionItemDto(
                AttentionKind.FailureUnacknowledged,
                AlertSeverity.Error,
                task.Id,
                task.AgentSessionId,
                task.AgentId,
                null,
                task.Title,
                $"Failed before dispatch; no completion note has reached session {session} — reminder {task.CheckCount}/{max}",
                Evidence(task.FailureReason ?? "No failure reason was recorded.", checkDigests.GetValueOrDefault(task.Id)),
                task.CompletedAt,
                costs.GetValueOrDefault(task.Id),
                [AttentionAction.Retry, AttentionAction.OpenDrawer]);
        }).ToList();
    }

    // ---- CARD-0247: an orchestrator did a cold investigation run --------------------------------

    private async Task<List<AttentionItemDto>> BuildOrchestratorInvestigationItemsAsync(
        DateTime since, CancellationToken ct)
    {
        var rows = await _db.AgentIncidents.AsNoTracking()
            .Where(i => i.Kind == AgentIncidentKind.OrchestratorInvestigation
                && i.CreatedAt >= since
                && i.SessionId != null)
            .Select(i => new { i.AgentId, i.SessionId, i.Message, i.CreatedAt, i.FailureReason })
            .ToListAsync(ct);
        if (rows.Count == 0)
            return [];

        var agentIds = rows.Where(r => r.AgentId is not null).Select(r => r.AgentId!.Value).Distinct().ToList();
        var agentNames = agentIds.Count == 0
            ? new Dictionary<Guid, string>()
            : await _db.Agents.AsNoTracking()
                .Where(a => agentIds.Contains(a.Id))
                .Select(a => new { a.Id, a.Name })
                .ToDictionaryAsync(a => a.Id, a => a.Name, ct);

        return rows.Select(r =>
        {
            var shortSession = DelegationReportFormatter.Short(r.SessionId!.Value);
            var title = r.AgentId is Guid agentId && agentNames.TryGetValue(agentId, out var name)
                ? name
                : $"Orchestrator session {shortSession}";
            var actions = r.AgentId is null
                ? new[] { AttentionAction.OpenDrawer }
                : new[] { AttentionAction.OpenAgent, AttentionAction.OpenDrawer };
            return new AttentionItemDto(
                AttentionKind.OrchestratorInvestigation,
                AlertSeverity.Warning,
                null,
                r.SessionId,
                r.AgentId,
                null,
                title,
                r.Message,
                Excerpt(
                    "The orchestrator read source files itself instead of dispatching a Debug "
                    + "delegate. Detection only — nothing is killed. "
                    + (r.FailureReason ?? "")),
                r.CreatedAt,
                null,
                actions);
        }).ToList();
    }

    // ---- CARD-0251: declared orchestrator launching from the checkout ----------------------------

    private async Task<List<AttentionItemDto>> BuildOrchestratorWorkspaceItemsAsync(
        DateTime since, CancellationToken ct)
    {
        var rows = await _db.AgentIncidents.AsNoTracking()
            .Where(i => i.Kind == AgentIncidentKind.OrchestratorWorkspaceUnconfigured
                && i.CreatedAt >= since
                && i.AgentId != null)
            .Select(i => new { i.AgentId, i.SessionId, i.Message, i.CreatedAt })
            .ToListAsync(ct);
        if (rows.Count == 0)
            return [];

        var agentIds = rows.Select(r => r.AgentId!.Value).Distinct().ToList();
        var agentNames = await _db.Agents.AsNoTracking()
            .Where(a => agentIds.Contains(a.Id))
            .Select(a => new { a.Id, a.Name })
            .ToDictionaryAsync(a => a.Id, a => a.Name, ct);

        return rows.Select(r =>
        {
            var title = r.AgentId is Guid agentId && agentNames.TryGetValue(agentId, out var name)
                ? name
                : "Orchestrator workspace";
            return new AttentionItemDto(
                AttentionKind.OrchestratorWorkspace,
                AlertSeverity.Warning,
                null,
                r.SessionId,
                r.AgentId,
                null,
                title,
                r.Message,
                Excerpt(
                    "The orchestrator is running in the checkout (or an unapproved/nested sibling) "
                    + "instead of a dedicated workspace. Detection only — the launch was not blocked. "
                    + "scripts/antiphon orchestrator-workspace plan previews the move."),
                r.CreatedAt,
                null,
                [AttentionAction.OpenAgent, AttentionAction.OpenDrawer]);
        }).ToList();
    }

    // ---- CARD-0292: queued input that never converted --------------------------------------------

    /// <summary>
    private async Task<List<AttentionItemDto>> BuildRemoteControlModalItemsAsync(CancellationToken ct)
    {
        var open = await _db.RemoteControlModalEpisodes.AsNoTracking()
            .Where(e => e.ResolvedAt == null)
            .ToListAsync(ct);
        if (open.Count == 0)
            return [];

        var sessionIds = open.Select(e => e.SessionId).Distinct().ToList();
        var sessions = await _db.AgentSessions.AsNoTracking()
            .Where(s => sessionIds.Contains(s.Id))
            .Select(s => new { s.Id, s.Status })
            .ToListAsync(ct);
        var live = sessions
            .Where(s => s.Status is SessionStatus.Starting or SessionStatus.Running or SessionStatus.Stopping)
            .Select(s => s.Id)
            .ToHashSet();

        var agentRows = await _db.Agents.AsNoTracking()
            .Where(a => a.PersistentSessionId != null)
            .Select(a => new { a.Id, a.Name, a.PersistentSessionId })
            .ToListAsync(ct);
        var agentsBySession = agentRows
            .Where(a => Guid.TryParse(a.PersistentSessionId, out _))
            .ToDictionary(a => Guid.Parse(a.PersistentSessionId!), a => (a.Id, a.Name));

        var items = new List<AttentionItemDto>();
        foreach (var episode in open)
        {
            if (!live.Contains(episode.SessionId))
                continue;
            agentsBySession.TryGetValue(episode.SessionId, out var agent);
            var title = agent.Name ?? $"Session {DelegationReportFormatter.Short(episode.SessionId)}";
            var working = episode.TranscriptWorking == true ? "working" : "idle";
            var esc = episode.DismissalIntentAt is null
                ? "Esc withheld"
                : episode.DismissalVerifiedAt is not null
                    ? "Esc verified"
                    : "Esc attempted";
            var headline = "Remote Control menu blocks input";
            var evidence =
                $"Observed {episode.FirstObservedAt:u}. Session is {working}. {esc}. "
                + "Input conversion remains unproven. Episode "
                + RemoteControlRecoveryService.EpisodeReason(episode.Id)
                + ".";
            var actions = agent.Id == Guid.Empty
                ? new[] { AttentionAction.OpenDrawer }
                : new[] { AttentionAction.OpenAgent, AttentionAction.OpenDrawer };
            items.Add(new AttentionItemDto(
                AttentionKind.RemoteControlModal,
                episode.ChannelBound ? AlertSeverity.Critical : AlertSeverity.Warning,
                null,
                episode.SessionId,
                agent.Id == Guid.Empty ? null : agent.Id,
                null,
                title,
                headline,
                evidence,
                episode.FirstObservedAt,
                null,
                actions,
                ConditionKey: RemoteControlRecoveryService.EpisodeReason(episode.Id)));
        }

        return items;
    }

    /// <summary>
    /// Projects <see cref="AttentionKind.QueuedInputStuck"/> from open
    /// <see cref="AgentIncidentKind.QueuedInputNeverConverted"/> incidents, so the row appears in
    /// the feed at Warning — not only via the recent-critical sweep when channel-bound. "Open" is
    /// re-verified at read time with the sweep's own closure predicate (any conversion or drain
    /// past the episode's enqueue closes it) plus a live-session check, so the row exists because
    /// the condition holds now — the ProgressStalled discipline.
    /// </summary>
    private async Task<List<AttentionItemDto>> BuildQueuedInputStuckItemsAsync(
        DateTime since, CancellationToken ct)
    {
        var rows = await _db.AgentIncidents.AsNoTracking()
            .Where(i => i.Kind == AgentIncidentKind.QueuedInputNeverConverted
                && i.CreatedAt >= since
                && i.SessionId != null)
            .Select(i => new { i.AgentId, i.SessionId, i.Severity, i.Message, i.CreatedAt, i.FailureReason })
            .ToListAsync(ct);
        if (rows.Count == 0)
            return [];

        // One row per episode — the ladder re-raises the same episode at a higher severity, and
        // the feed wants the latest word, not the history.
        var episodes = rows
            .GroupBy(r => (r.SessionId!.Value, r.FailureReason))
            .Select(g => g.OrderByDescending(r => r.CreatedAt).First())
            .ToList();

        var sessionIds = episodes.Select(e => e.SessionId!.Value).Distinct().ToList();
        var liveSessions = (await _db.AgentSessions.AsNoTracking()
                .Where(s => sessionIds.Contains(s.Id)
                    && (s.Status == SessionStatus.Starting
                        || s.Status == SessionStatus.Running
                        || s.Status == SessionStatus.Stopping))
                .Select(s => s.Id)
                .ToListAsync(ct))
            .ToHashSet();

        var agentIds = episodes.Where(r => r.AgentId is not null).Select(r => r.AgentId!.Value).Distinct().ToList();
        var agentNames = agentIds.Count == 0
            ? new Dictionary<Guid, string>()
            : await _db.Agents.AsNoTracking()
                .Where(a => agentIds.Contains(a.Id))
                .Select(a => new { a.Id, a.Name })
                .ToDictionaryAsync(a => a.Id, a => a.Name, ct);

        var items = new List<AttentionItemDto>();
        foreach (var episode in episodes)
        {
            var sessionId = episode.SessionId!.Value;
            if (!liveSessions.Contains(sessionId))
                continue;
            if (await _db.RemoteControlModalEpisodes.AsNoTracking().AnyAsync(
                    e => e.SessionId == sessionId && e.ResolvedAt == null, ct))
                continue;
            if (!QueuedInputWatchdogService.TryParseEpisodeKey(episode.FailureReason, out var enqueueSeq))
                continue;
            if (await new QueuedInputWatchdogStore(_db).IsEpisodeClosedAsync(sessionId, enqueueSeq, ct))
                continue;

            var shortSession = DelegationReportFormatter.Short(sessionId);
            var title = episode.AgentId is Guid agentId && agentNames.TryGetValue(agentId, out var name)
                ? name
                : $"Session {shortSession}";
            var actions = episode.AgentId is null
                ? new[] { AttentionAction.OpenDrawer }
                : new[] { AttentionAction.OpenAgent, AttentionAction.OpenDrawer };
            items.Add(new AttentionItemDto(
                AttentionKind.QueuedInputStuck,
                episode.Severity,
                null,
                sessionId,
                episode.AgentId,
                null,
                title,
                episode.Message,
                Excerpt(
                    "Input was accepted by the TUI and never became a prompt — the swallowed-input "
                    + "shape a blocking modal produces. Detection only: nothing is killed or typed. "
                    + (episode.FailureReason ?? "")),
                episode.CreatedAt,
                null,
                actions));
        }

        return items;
    }

    // ---- CARD-0312: the boot prompt the model never answered -------------------------------------

    /// <summary>
    /// Projects <see cref="AttentionKind.LivenessProbeFailed"/> for a boot prompt the model never
    /// answered. This is where the human escalation lives, per AGENTS.md — a decision belongs on
    /// the attention feed, never a new column or an alert sink.
    ///
    /// <para><b>A taskless AlwaysOn session (CARD-1156, option A)</b> is projected by
    /// <see cref="StandingBootAttentionProjection"/> from its CURRENT boot facts: Warning from the boot
    /// due, Error from the operator due, both computed from the session's current facts, and once the
    /// clock stage is due the row does not depend on whether a receipt was saved, how old it is or
    /// whether the prune removed it. The current receipts the projection read are struck off the
    /// recent-incident sweep (<paramref name="attachedIncidents"/>); when that optional read fails,
    /// none is attached and they stay ordinary recent-incident history.</para>
    ///
    /// <para><b>Everything else</b> keeps the legacy projection from open <c>bootSeq=</c> incidents, on
    /// the <see cref="BuildQueuedInputStuckItemsAsync"/> pattern: one row per episode, re-verified at
    /// read time against a live session AND a boot prompt that is still unanswered, so the row
    /// exists because the condition holds NOW rather than because it once did. A legacy row is
    /// suppressed for a session the standing projection covers (old restart-ladder history must not
    /// duplicate the current row) and for a live session an open task owns (CARD-1151's task row);
    /// a suppressed row of either severity is also struck off the recent-incident sweep
    /// (<paramref name="attachedIncidents"/>). Legacy rows of other sessions, including dead ones,
    /// stay ordinary recent-incident history.</para>
    /// </summary>
    private async Task<List<AttentionItemDto>> BuildBootReplyMissingItemsAsync(
        DateTime now, DateTime since, HashSet<Guid> attachedIncidents, CancellationToken ct)
    {
        var standing = await StandingBootAttentionProjection.ProjectAsync(
            new StandingBootAttentionStore(_db), new BootReplyStore(_db), _delegation, now, _logger, ct);
        attachedIncidents.UnionWith(standing.AttachedReceipts);
        var items = new List<AttentionItemDto>(standing.Items);

        var rows = await _db.AgentIncidents.AsNoTracking()
            .Where(i => i.Kind == AgentIncidentKind.LivenessProbeFailed
                && i.CreatedAt >= since
                && i.SessionId != null
                && i.FailureReason != null
                && i.FailureReason.StartsWith("bootSeq="))
            .Select(i => new { i.Id, i.AgentId, i.SessionId, i.Severity, i.Message, i.CreatedAt, i.FailureReason })
            .ToListAsync(ct);
        // A suppressed legacy row is struck off the recent-incident sweep too, at any severity, so
        // its Error twin cannot reappear there with the retired restart wording.
        var covered = rows
            .Where(r => standing.Covered.Contains(r.SessionId!.Value) || standing.TaskOwned.Contains(r.SessionId!.Value))
            .Select(r => r.Id)
            .ToHashSet();
        attachedIncidents.UnionWith(covered);
        rows = rows.Where(r => !covered.Contains(r.Id)).ToList();
        if (rows.Count == 0)
            return items;

        var episodes = rows
            .GroupBy(r => (r.SessionId!.Value, r.FailureReason))
            .Select(g => g.OrderByDescending(r => r.CreatedAt).First())
            .ToList();

        var sessionIds = episodes.Select(e => e.SessionId!.Value).Distinct().ToList();
        // Live, and owned by no open task: an open task's boot silence is CARD-1151's task row, and
        // its legacy rows are struck off the recent-incident sweep like a covered session's.
        var live = await _db.AgentSessions.AsNoTracking()
            .Where(s => sessionIds.Contains(s.Id)
                && (s.Status == SessionStatus.Starting
                    || s.Status == SessionStatus.Running
                    || s.Status == SessionStatus.Stopping))
            .Select(s => new
            {
                s.Id,
                TaskOwned = _db.AgentTasks.Any(t => t.AgentSessionId == s.Id
                    && (t.Status == AgentTaskStatus.Queued
                        || t.Status == AgentTaskStatus.Dispatched
                        || t.Status == AgentTaskStatus.Working
                        || t.Status == AgentTaskStatus.Blocked)),
            })
            .ToListAsync(ct);
        var taskOwned = live.Where(s => s.TaskOwned).Select(s => s.Id).ToHashSet();
        attachedIncidents.UnionWith(rows.Where(r => taskOwned.Contains(r.SessionId!.Value)).Select(r => r.Id));
        var liveSessions = live.Where(s => !s.TaskOwned).Select(s => s.Id).ToHashSet();

        var agentIds = episodes.Where(r => r.AgentId is not null).Select(r => r.AgentId!.Value).Distinct().ToList();
        var agentNames = agentIds.Count == 0
            ? new Dictionary<Guid, string>()
            : await _db.Agents.AsNoTracking()
                .Where(a => agentIds.Contains(a.Id))
                .Select(a => new { a.Id, a.Name })
                .ToDictionaryAsync(a => a.Id, a => a.Name, ct);

        foreach (var episode in episodes)
        {
            var sessionId = episode.SessionId!.Value;
            if (!liveSessions.Contains(sessionId))
                continue;
            if (!long.TryParse(episode.FailureReason.AsSpan("bootSeq=".Length), out var bootSequence))
                continue;

            // Read-time re-verification: any qualifying model row past the boot prompt closes the
            // episode, whoever produced it — the retry, a late first token, or a human.
            var answered = await _db.TranscriptEntries.AsNoTracking()
                .Where(t => t.AgentSessionId == sessionId && t.Sequence > bootSequence)
                .Select(t => t.Kind)
                .ToListAsync(ct);
            if (answered.Any(BootReplyWatch.IsModelReply))
                continue;

            var title = episode.AgentId is Guid agentId && agentNames.TryGetValue(agentId, out var name)
                ? name
                : $"Session {DelegationReportFormatter.Short(sessionId)}";
            var actions = episode.AgentId is null
                ? new[] { AttentionAction.OpenDrawer }
                : new[] { AttentionAction.OpenAgent, AttentionAction.OpenDrawer };
            // Model rows after bootSeq were the only read. No prompt record was matched, so this
            // states that silence and the sequence (CARD-1160).
            items.Add(new AttentionItemDto(
                AttentionKind.LivenessProbeFailed,
                episode.Severity,
                null,
                sessionId,
                episode.AgentId,
                null,
                title,
                episode.Message,
                Excerpt(
                    $"No assistant, thinking, tool or turn-end row after boot sequence {bootSequence}. "
                    + (episode.FailureReason ?? "")),
                episode.CreatedAt,
                null,
                actions));
        }

        return items;
    }

    // ---- CARD-0239: standing agent that outlived its task ---------------------------------------

    /// <summary>
    /// Warning-only, self-clearing projection of a non-AlwaysOn agent that finished (or lost)
    /// its one job and nothing retired it. Detection only — nothing here stops an agent.
    /// </summary>
    private async Task<List<AttentionItemDto>> BuildModelAvailabilityHoldItemsAsync(
        DateTime now, CancellationToken ct)
    {
        var holds = await _db.ModelAvailabilityHolds.AsNoTracking()
            .Where(h => h.ClearedAt == null && (h.DisabledUntil == null || h.DisabledUntil > now))
            .OrderBy(h => h.HitAt)
            .ToListAsync(ct);
        if (holds.Count == 0)
            return [];

        var heldKeys = holds
            .Select(h => (h.Kind, h.ModelAlias))
            .ToHashSet();
        var kindWide = holds
            .Where(h => h.ModelAlias == ModelAlias.KindWide)
            .Select(h => h.Kind)
            .ToHashSet();
        var available = ModelAlias.DelegatableAliases
            .Where(a => !kindWide.Contains(a.Kind) && !heldKeys.Contains((a.Kind, a.Alias)))
            .Select(a => a.Alias)
            .ToList();
        var availableSentence = available.Count == 0 ? "(none)" : string.Join(", ", available);

        var freshCutoff = now - TimeSpan.FromMinutes(180);
        var samples = await _db.SubscriptionUsageSamples.AsNoTracking()
            .Where(s => s.ParseStatus == SubscriptionUsageParseStatus.Parsed
                && s.RemainingPercent != null
                && s.ObservedAt >= freshCutoff)
            .ToListAsync(ct);
        var latestByKind = samples
            .GroupBy(s => s.Provider)
            .ToDictionary(g => g.Key, g => g.OrderByDescending(s => s.ObservedAt).First());

        var items = new List<AttentionItemDto>(holds.Count);
        foreach (var hold in holds)
        {
            var alias = hold.ModelAlias;
            var name = alias == ModelAlias.KindWide ? hold.Kind.ToString() : alias;
            string headline;
            if (hold.Source == ModelAvailabilitySource.Manual)
            {
                headline = hold.DisabledUntil is { } manualUntil
                    ? $"{name} held until {manualUntil:yyyy-MM-ddTHH:mm:ssZ} (manual); dispatch paused for {name}"
                    : $"{name} held (manual, until cleared); dispatch paused for {name}; available: {availableSentence}";
            }
            else if (hold.DisabledUntil is { } until)
            {
                var remaining = until - now;
                if (hold.Reason.Contains("no reset stated", StringComparison.Ordinal))
                {
                    headline =
                        $"{alias} exhausted — provider gave no reset; fallback retry {until:yyyy-MM-ddTHH:mm:ssZ} (in {Duration(remaining)}); "
                        + $"dispatch paused for {alias}";
                }
                else
                {
                    var zone = ExtractZone(hold.Reason) ?? "UTC";
                    var local = until.ToString("HH:mm");
                    if (hold.Reason.Contains("resets ", StringComparison.Ordinal)
                        && hold.Reason.Length >= 24)
                    {
                        // Reason is "session-limit resets HH:mm Zone".
                        var resetsAt = hold.Reason.IndexOf("resets ", StringComparison.Ordinal);
                        if (resetsAt >= 0)
                        {
                            var rest = hold.Reason[(resetsAt + "resets ".Length)..];
                            var parts = rest.Split(' ', 2, StringSplitOptions.RemoveEmptyEntries);
                            if (parts.Length >= 1)
                                local = parts[0];
                            if (parts.Length >= 2)
                                zone = parts[1];
                        }
                    }

                    headline =
                        $"{alias} exhausted — resets {local} {zone} (in {Duration(remaining)}); "
                        + $"dispatch paused for {alias}";
                }
            }
            else
            {
                headline =
                    $"{alias} exhausted (no reset stated); dispatch paused for {alias}; "
                    + $"available: {availableSentence}";
            }

            var evidenceBits = new List<string>();
            if (!string.IsNullOrWhiteSpace(hold.RawText))
                evidenceBits.Add(Excerpt(hold.RawText));
            if (hold.SourceSessionId is { } session)
                evidenceBits.Add($"source session {session:D}");
            if (hold.DisabledUntil is { } untilEvidence)
                evidenceBits.Add($"disabled until {untilEvidence:u}");
            else
                evidenceBits.Add("disabled until cleared");
            if (latestByKind.TryGetValue(hold.Kind, out var sample) && sample.RemainingPercent is { } pct)
                evidenceBits.Add($"latest {hold.Kind} sample {pct:0.#}% remaining (observed {sample.ObservedAt:u})");

            items.Add(new AttentionItemDto(
                AttentionKind.ModelAvailabilityHold,
                AlertSeverity.Error,
                hold.SourceTaskId,
                hold.SourceSessionId,
                null,
                null,
                $"{hold.Kind} {alias}",
                headline,
                string.Join("\n", evidenceBits),
                hold.HitAt,
                null,
                [AttentionAction.ClearHold],
                ModelKind: hold.Kind.ToString(),
                ModelAlias: alias));
        }

        return items;
    }

    /// <summary>
    /// CARD-0412: exhausted capacity-recovery waits. Derived from the durable wait so incident
    /// pruning cannot hide a still-blocked episode.
    /// </summary>
    private async Task<List<AttentionItemDto>> BuildStandingSpecialistHealthItemsAsync(CancellationToken ct)
    {
        if (!_delegation.Enabled || !_delegation.CheckEnabled || !_delegation.CheckInterpreterEnabled) return [];
        var rows = await _db.StandingSpecialistHealths.AsNoTracking()
            .Where(h => h.Status != StandingSpecialistHealthStatus.Healthy && h.Status != StandingSpecialistHealthStatus.Disabled)
            .ToListAsync(ct);
        var items = new List<AttentionItemDto>();
        foreach (var row in rows)
        {
            if (!await _db.Agents.AnyAsync(a => a.Id == row.AgentId && a.AlwaysOn, ct)
                || await _db.StandingSpecialistRoutings.AnyAsync(r => r.AgentId == row.AgentId && !r.Enabled, ct)
                || await _db.AgentSupervisionStates.AnyAsync(s => s.AgentId == row.AgentId
                    && (s.Suspended || s.LivenessLatchedAt != null || s.HerdrFailureHeldAt != null), ct)) continue;
            items.Add(new(AttentionKind.StandingSpecialistHealth,
                row.Status == StandingSpecialistHealthStatus.Unavailable ? AlertSeverity.Error : AlertSeverity.Warning,
                row.LastAttemptTaskId, null, row.AgentId, null,
                $"Check interpreter: {row.Status}",
                row.Reason ?? "Inspect Check interpreter readiness.",
                $"{row.CandidateSummary}\nFailed requests: {row.ConsecutiveFailedRequests}; last valid Check: {row.LastValidCheckAt?.ToString("O") ?? "none"}.",
                row.UnavailableSince ?? row.FirstFailureAt ?? row.UpdatedAt, null,
                row.LastAttemptTaskId is null ? [AttentionAction.OpenAgent] : [AttentionAction.OpenAgent, AttentionAction.OpenDrawer]));
        }
        return items;
    }

    private async Task<List<AttentionItemDto>> BuildCompactionContinuationItemsAsync(CancellationToken ct)
    {
        var rows = await _db.CheckCompactionRecoveries.AsNoTracking()
            .Where(r => CheckCompactionRecoveryStates.Unresolved.Contains(r.State))
            .ToListAsync(ct);
        var items = new List<AttentionItemDto>();
        foreach (var row in rows)
        {
            var error = row.State is CheckCompactionRecoveryState.NeedsDecision
                or CheckCompactionRecoveryState.DisabledNeedsDecision;
            var phase = row.State == CheckCompactionRecoveryState.AwaitingCheck
                ? "resumed; validation pending"
                : row.State.ToString();
            items.Add(new AttentionItemDto(
                AttentionKind.CompactionContinuationStalled,
                error ? AlertSeverity.Error : AlertSeverity.Warning,
                row.UsefulCheckTaskId ?? row.OwningCheckTaskId,
                row.SessionId,
                row.PhysicalAgentId,
                null,
                "Compaction continuation stalled",
                $"Automatic stop/resume {row.Id:D} is {phase}. Boundary {row.BoundarySequence?.ToString() ?? row.BoundaryIdentity} since {row.DetectedAt:u}.",
                $"operation {row.Id:D}; generation {row.AcceptedStartedAt:O}; reason {row.Reason ?? "none"}; actor {CheckCompactionRecovery.Actor}.",
                row.DetectedAt,
                null,
                [AttentionAction.OpenAgent, AttentionAction.OpenDrawer],
                ConditionKey: $"compaction-continuation:{row.Id:N}"));
        }

        return items;
    }

    private async Task<List<AttentionItemDto>> BuildCapacityRecoveryExhaustedItemsAsync(
        DateTime now, CancellationToken ct)
    {
        var waits = await _db.CapacityRecoveryWaits.AsNoTracking()
            .Where(w => w.State == CapacityRecoveryWaitState.Exhausted)
            .ToListAsync(ct);
        var items = new List<AttentionItemDto>();
        foreach (var wait in waits)
        {
            items.Add(new AttentionItemDto(
                AttentionKind.CapacityRecoveryExhausted,
                AlertSeverity.Error,
                wait.TaskId,
                wait.SessionId,
                wait.AgentId,
                null,
                "Capacity retries paused",
                $"Capacity recovery paused after {wait.AdmissionCount} attempts; latest wall {wait.RequestedAlias ?? wait.RequestedKind.ToString()}; manual continuation required.",
                $"wait {wait.Id:D}; action {wait.ActionKey}; due {wait.DueAt:u}",
                wait.BlockedAt,
                null,
                wait.TaskId is null
                    ? [AttentionAction.OpenAgent]
                    : [AttentionAction.OpenDrawer, AttentionAction.OpenAgent]));
        }

        return items;
    }

    /// <summary>
    /// CARD-0057 S5: a schedule whose last fire skipped, refused, failed, or is stuck at Claimed.
    /// Warning. Detection only. <c>SkippedLate</c> is a fire row, not this.
    /// </summary>
    private async Task<List<AttentionItemDto>> BuildScheduleMisfireItemsAsync(
        DateTime now, CancellationToken ct)
    {
        var stuckAfter = TimeSpan.FromSeconds(Math.Max(1, _schedules.SweepSeconds) * 12);
        var stuckBefore = now - stuckAfter;
        var misfireOutcomes = new[]
        {
            ScheduleFireOutcome.SkippedNoSession,
            ScheduleFireOutcome.SkippedTargetGone,
            ScheduleFireOutcome.Refused,
            ScheduleFireOutcome.Failed,
        };

        var rows = await _db.Schedules.AsNoTracking()
            .Include(s => s.Agent)
            .Include(s => s.Card)
            .Where(s => s.Enabled
                && ((s.LastOutcome != null && misfireOutcomes.Contains(s.LastOutcome.Value))
                    || _db.ScheduleFires.Any(f =>
                        f.ScheduleId == s.Id
                        && f.Outcome == ScheduleFireOutcome.Claimed
                        && f.CompletedAt == null
                        && f.ClaimedAt <= stuckBefore)))
            .ToListAsync(ct);

        var items = new List<AttentionItemDto>(rows.Count);
        foreach (var schedule in rows)
        {
            var stuck = await _db.ScheduleFires.AsNoTracking()
                .Where(f => f.ScheduleId == schedule.Id
                    && f.Outcome == ScheduleFireOutcome.Claimed
                    && f.CompletedAt == null
                    && f.ClaimedAt <= stuckBefore)
                .OrderByDescending(f => f.FireNumber)
                .FirstOrDefaultAsync(ct);

            var outcome = stuck is not null
                ? ScheduleFireOutcome.Claimed
                : schedule.LastOutcome ?? ScheduleFireOutcome.Failed;
            var headline = stuck is not null
                ? $"{schedule.Name}: fire #{stuck.FireNumber} stuck at Claimed"
                : $"{schedule.Name}: {outcome}";
            var evidence = stuck is not null
                ? $"claimed {stuck.ClaimedAt:u}; the worker has not completed this fire"
                : schedule.LastOutcomeDetail ?? outcome.ToString();

            var actions = new List<AttentionAction>();
            if (schedule.AgentId is not null)
                actions.Add(AttentionAction.OpenAgent);
            if (schedule.CardId is not null)
                actions.Add(AttentionAction.OpenCard);

            items.Add(new AttentionItemDto(
                AttentionKind.ScheduleMisfired,
                AlertSeverity.Warning,
                null,
                null,
                schedule.AgentId,
                null,
                schedule.Name,
                headline,
                evidence,
                stuck?.ClaimedAt ?? schedule.LastFiredAt ?? schedule.UpdatedAt,
                null,
                actions,
                CardId: schedule.CardId,
                BoardId: schedule.Card?.BoardId));
        }

        return items;
    }

    private static string? ExtractZone(string reason)
    {
        var idx = reason.LastIndexOf(' ');
        return idx < 0 ? null : reason[(idx + 1)..];
    }

    private async Task<List<AttentionItemDto>> BuildDelegationCapabilityItemsAsync(
        DateTime since, CancellationToken ct)
    {
        var events = await _db.DelegationCapabilityEvents.AsNoTracking()
            .Where(e => e.At >= since)
            .OrderByDescending(e => e.At)
            .ToListAsync(ct);
        if (events.Count == 0)
            return [];

        var capabilityIds = events.Select(e => e.CapabilityId).Distinct().ToList();
        var names = await _db.DelegationCapabilities.AsNoTracking()
            .Where(c => capabilityIds.Contains(c.Id))
            .ToDictionaryAsync(c => c.Id, c => c.Name, ct);

        var items = new List<AttentionItemDto>(events.Count);
        foreach (var ev in events)
        {
            var name = names.GetValueOrDefault(ev.CapabilityId) ?? ev.CapabilityId.ToString("D");
            var verb = ev.Type switch
            {
                DelegationCapabilityEventType.Issued => "issued",
                DelegationCapabilityEventType.Rotated => "rotated",
                DelegationCapabilityEventType.Revoked => "revoked",
                _ => ev.Type.ToString().ToLowerInvariant(),
            };
            var severity = ev.Type == DelegationCapabilityEventType.Revoked
                ? AlertSeverity.Warning
                : AlertSeverity.Info;
            items.Add(new AttentionItemDto(
                AttentionKind.DelegationCapability,
                severity,
                TaskId: null,
                SessionId: null,
                AgentId: null,
                MessageId: null,
                Title: name,
                Headline: $"Capability '{name}' {verb}",
                Evidence: Excerpt(ev.Detail),
                SinceUtc: ev.At,
                SubtreeCostUsd: null,
                Actions: []));
        }

        return items;
    }

    private async Task<List<AttentionItemDto>> BuildAgentOutlivedTaskItemsAsync(
        DateTime now, CancellationToken ct)
    {
        var candidates = await _db.Agents.AsNoTracking()
            .Where(a => !a.AlwaysOn
                && !a.IsPoolDelegate
                && (a.Status == AgentStatus.Running
                    || a.Status == AgentStatus.Idle
                    || a.Status == AgentStatus.Stopped
                    || a.Status == AgentStatus.Failed
                    || a.Status == AgentStatus.Disconnected)
                && !_db.AgentTasks.Any(t => t.AgentId == a.Id
                    && (t.Status == AgentTaskStatus.Queued
                        || t.Status == AgentTaskStatus.Dispatched
                        || t.Status == AgentTaskStatus.Working
                        || t.Status == AgentTaskStatus.Blocked))
                && !_db.ChatChannels.Any(ch => ch.AgentId == a.Id))
            .Select(a => new
            {
                a.Id,
                a.Name,
                a.Status,
                a.WorkingDirectory,
                a.BoardId,
                a.PersistentSessionId,
                a.CreatedAt,
                a.UpdatedAt,
            })
            .ToListAsync(ct);
        if (candidates.Count == 0)
            return [];

        var projects = await _db.Projects.AsNoTracking()
            .Select(p => new { p.Id, p.LocalRepositoryPath })
            .ToListAsync(ct);
        var liveCardProjectIds = (await _db.Cards.AsNoTracking()
                .Where(c => c.ArchivedAt == null)
                .Select(c => c.Board.ProjectId)
                .Distinct()
                .ToListAsync(ct))
            .ToHashSet();
        var liveCardProjectPaths = projects
            .Where(p => liveCardProjectIds.Contains(p.Id) && !string.IsNullOrWhiteSpace(p.LocalRepositoryPath))
            .Select(p => p.LocalRepositoryPath!)
            .ToList();

        candidates = candidates
            .Where(a => liveCardProjectPaths.TrueForAll(path => !AgentService.PathsMatch(a.WorkingDirectory, path)))
            .ToList();
        if (candidates.Count == 0)
            return [];

        var items = new List<AttentionItemDto>();

        // Arm 1 — live idle. Unparseable / missing / not-Running sessions skip silently:
        // DeadSession and SessionDisagreement own latch-vs-reality drift.
        var liveIdle = candidates.Where(a => a.Status == AgentStatus.Running).ToList();
        var parsedSessions = new List<(Guid AgentId, string AgentName, string WorkingDirectory,
            AgentStatus Status, Guid SessionId)>();
        foreach (var agent in liveIdle)
        {
            if (!Guid.TryParse(agent.PersistentSessionId, out var sessionId))
                continue;
            parsedSessions.Add((agent.Id, agent.Name, agent.WorkingDirectory, agent.Status, sessionId));
        }

        if (parsedSessions.Count > 0)
        {
            var sessionIds = parsedSessions.Select(s => s.SessionId).Distinct().ToList();
            var runningSessions = (await _db.AgentSessions.AsNoTracking()
                    .Where(s => sessionIds.Contains(s.Id) && s.Status == SessionStatus.Running)
                    .Select(s => s.Id)
                    .ToListAsync(ct))
                .ToHashSet();
            var live = parsedSessions.Where(s => runningSessions.Contains(s.SessionId)).ToList();
            var liveIds = live.Select(s => s.SessionId).Distinct().ToList();
            var working = liveIds.Count == 0
                ? new Dictionary<Guid, bool>()
                : (await SessionMessageQueueService.IsWorkingBatchAsync(_db, liveIds, ct))
                    .ToDictionary(kv => kv.Key, kv => kv.Value);

            var idle = live.Where(s => !working.GetValueOrDefault(s.SessionId)).ToList();
            var idleIds = idle.Select(s => s.SessionId).Distinct().ToList();
            var newestBySession = idleIds.Count == 0
                ? new Dictionary<Guid, DateTime>()
                : (await _db.TranscriptEntries.AsNoTracking()
                        .Where(e => idleIds.Contains(e.AgentSessionId))
                        .GroupBy(e => e.AgentSessionId)
                        .Select(g => new { SessionId = g.Key, Newest = g.Max(e => e.Timestamp ?? e.CreatedAt) })
                        .ToListAsync(ct))
                    .ToDictionary(x => x.SessionId, x => x.Newest);

            var idleCutoff = now - AgentLiveIdleThreshold;
            foreach (var agent in idle)
            {
                // Zero transcript rows is CardlessDetailsNoPrompt / NeverStarted territory.
                if (!newestBySession.TryGetValue(agent.SessionId, out var newest))
                    continue;
                if (newest > idleCutoff)
                    continue;

                var age = now - newest;
                items.Add(new AttentionItemDto(
                    AttentionKind.AgentOutlivedTask,
                    AlertSeverity.Warning,
                    null,
                    agent.SessionId,
                    agent.AgentId,
                    null,
                    agent.AgentName,
                    $"Standing agent idle {Duration(age)} with no task.",
                    Evidence(
                        $"Status {agent.Status}, cwd {agent.WorkingDirectory}. "
                        + $"Last transcript {newest:u}. No open task, not AlwaysOn, not channel-bound. "
                        + "Nothing will stop it automatically; stop the agent once its work is "
                        + "confirmed done, or give it a task.",
                        check: null),
                    newest,
                    null,
                    [AttentionAction.OpenAgent]));
            }
        }

        // Arm 2 — leftover identity. The status latch IS the "no live session" fact;
        // SessionDisagreement owns drift.
        var leftoverCutoff = now - AgentLeftoverThreshold;
        var leftover = candidates
            .Where(a => (a.Status is AgentStatus.Idle or AgentStatus.Stopped
                    or AgentStatus.Failed or AgentStatus.Disconnected)
                && a.UpdatedAt <= leftoverCutoff)
            .ToList();

        if (leftover.Count > 0)
        {
            var boardIds = leftover
                .Where(a => a.BoardId is not null)
                .Select(a => a.BoardId!.Value)
                .Distinct()
                .ToList();
            var boards = boardIds.Count == 0
                ? new Dictionary<Guid, string>()
                : await _db.Boards.AsNoTracking()
                    .Where(b => boardIds.Contains(b.Id))
                    .ToDictionaryAsync(b => b.Id, b => b.Name, ct);
            var boardsWithCards = boardIds.Count == 0
                ? new HashSet<Guid>()
                : (await _db.Cards.AsNoTracking()
                        .Where(c => boardIds.Contains(c.BoardId) && c.ArchivedAt == null)
                        .Select(c => c.BoardId)
                        .Distinct()
                        .ToListAsync(ct))
                    .ToHashSet();
            var agentsOnBoard = boardIds.Count == 0
                ? new Dictionary<Guid, int>()
                : (await _db.Agents.AsNoTracking()
                        .Where(a => a.BoardId != null && boardIds.Contains(a.BoardId.Value))
                        .GroupBy(a => a.BoardId!.Value)
                        .Select(g => new { BoardId = g.Key, Count = g.Count() })
                        .ToListAsync(ct))
                    .ToDictionary(x => x.BoardId, x => x.Count);

            foreach (var agent in leftover)
            {
                var worktree = IsWorktreeCwd(agent.WorkingDirectory);
                string? boardShape = null;
                if (agent.BoardId is Guid boardId
                    && boards.TryGetValue(boardId, out var boardName)
                    && !boardsWithCards.Contains(boardId)
                    && agentsOnBoard.GetValueOrDefault(boardId) == 1
                    && BoardNameMatchesOneOff(boardName, agent.Name, agent.WorkingDirectory))
                {
                    boardShape = boardName;
                }

                if (!worktree && boardShape is null)
                    continue;

                var age = now - agent.UpdatedAt;
                var days = Math.Max(1, (int)age.TotalDays);
                var shape = worktree
                    ? $"worktree path '{agent.WorkingDirectory}'"
                    : $"sole agent on empty board '{boardShape}'";
                items.Add(new AttentionItemDto(
                    AttentionKind.AgentOutlivedTask,
                    AlertSeverity.Warning,
                    null,
                    null,
                    agent.Id,
                    null,
                    agent.Name,
                    $"Left-over one-off agent: {agent.Status} for {days} days with no task and no cards.",
                    Evidence(
                        $"Matched {shape}. No open task, not AlwaysOn, not channel-bound. "
                        + "Nothing will stop it automatically; delete it once its work is confirmed "
                        + "done, or keep it if it is still wanted.",
                        check: null),
                    agent.UpdatedAt,
                    null,
                    [AttentionAction.OpenAgent]));
            }
        }

        return items;
    }

    /// <summary>
    /// True when a segment of the stored working directory is <c>.worktrees</c>. The segments
    /// follow the spelling rule of <see cref="WorkingDirectoryIdentity"/>, not this host's: a
    /// Windows-spelled path splits on <c>\</c> and <c>/</c>, a POSIX path on <c>/</c> only, so
    /// the Windows server and a Linux runner agree (CARD-2070).
    /// </summary>
    internal static bool IsWorktreeCwd(string? workingDirectory)
    {
        if (string.IsNullOrWhiteSpace(workingDirectory))
            return false;
        char[] separators = WorkingDirectoryIdentity.IsWindowsPath(workingDirectory) ? ['\\', '/'] : ['/'];
        var parts = workingDirectory.Split(separators, StringSplitOptions.RemoveEmptyEntries);
        return parts.Any(p => p.Equals(".worktrees", StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    /// Minted one-off boards are named <c>DeriveProjectName(cwd, agentName)</c>, then
    /// <c>UniqueBoardNameAsync</c> may suffix <c> (2)</c>, <c> (3)</c>, … . StartsWith covers
    /// the suffix; the space-then-paren check stops "foo" matching "foobar".
    /// </summary>
    private static bool BoardNameMatchesOneOff(string boardName, string agentName, string workingDirectory)
    {
        var derived = AgentService.DeriveProjectName(workingDirectory, agentName);
        return NameMatchesMintedBoard(boardName, derived) || NameMatchesMintedBoard(boardName, agentName);
    }

    private static bool NameMatchesMintedBoard(string boardName, string expected)
    {
        if (string.IsNullOrWhiteSpace(expected))
            return false;
        if (string.Equals(boardName, expected, StringComparison.OrdinalIgnoreCase))
            return true;
        return boardName.StartsWith(expected, StringComparison.OrdinalIgnoreCase)
            && boardName.Length > expected.Length
            && boardName[expected.Length] == ' '
            && boardName.AsSpan(expected.Length).Contains('(');
    }

    // ---- the collapsed context group: recent failures --------------------------------------------

    private static List<AttentionItemDto> BuildRecentFailureItems(
        IReadOnlyList<AgentTask> failed,
        IReadOnlyDictionary<Guid, decimal> costs,
        IReadOnlyDictionary<Guid, CheckExplanation> checkDigests) =>
        failed.Select(task => new AttentionItemDto(
            AttentionKind.RecentFailure,
            AlertSeverity.Warning,
            task.Id,
            task.AgentSessionId,
            task.AgentId,
            null,
            task.Title,
            "Failed in the last 24h.",
            Evidence(task.FailureReason ?? "No failure reason was recorded.", checkDigests.GetValueOrDefault(task.Id)),
            task.CompletedAt,
            costs.GetValueOrDefault(task.Id),
            [AttentionAction.Retry, AttentionAction.OpenDrawer])).ToList();

    // ---- condition 8: the runner and the database disagree ---------------------------------------

    /// <summary>
    /// The one condition that is not a query (CARD-0035 slice 2): what the session runner says it is
    /// running, diffed against what the database believes.
    ///
    /// <para><b>Why this duplicates <c>SessionReconciliationService</c> on purpose.</b> That service
    /// is the thing that FIXES a disagreement — it re-adopts, it retries a kill. This one only
    /// reports, read-only, and it is the safety net that stays honest when reconciliation is broken,
    /// disabled, or itself the bug. A diagnostic view whose correctness depends on the machinery it
    /// exists to diagnose is not a safety net. Nothing here reaches into that service.</para>
    ///
    /// <para><b>Neither arm implies a kill.</b> The 2026-08-16 miss (CARD-0056) was a perfectly
    /// healthy session — the operator's own working conversation — marked Failed by a launch path
    /// that leaked what it started. A pass that resolved that mismatch by killing would have killed
    /// somebody mid-sentence, so the verb is offered to a human behind a confirm and the row says
    /// plainly that the live process may be the side that is right.</para>
    /// </summary>
    private async Task<List<AttentionItemDto>> BuildSessionDisagreementItemsAsync(
        IReadOnlyList<SessionRunnerSessionDto> runnerSessions,
        IReadOnlySet<Guid> deadSessions,
        CancellationToken ct)
    {
        var items = new List<AttentionItemDto>();

        var live = runnerSessions
            .Where(s => string.Equals(s.Status, RunnerRunningStatus, StringComparison.OrdinalIgnoreCase))
            .GroupBy(s => s.SessionId)
            .Select(g => g.First())
            .ToList();
        if (live.Count == 0)
            return items;

        var ids = live.Select(s => s.SessionId).ToList();
        var rows = await _db.AgentSessions.AsNoTracking()
            .Where(s => ids.Contains(s.Id))
            .Select(s => new { s.Id, s.Status, s.Cwd, s.DefinitionName, s.EndedAt, s.FailureReason })
            .ToListAsync(ct);
        var byId = rows.ToDictionary(r => r.Id);
        var owners = await ResolveSessionOwnersAsync(ids, ct);

        foreach (var runner in live)
        {
            var owner = owners.GetValueOrDefault(runner.SessionId);
            var shortId = runner.SessionId.ToString("N")[..8];
            var started = Utc(runner.StartedAt);
            var where = runner.HostPid is { } host
                ? $"pid {runner.Pid?.ToString() ?? "?"} in pty-host {host}"
                : $"pid {runner.Pid?.ToString() ?? "?"}";

            // Arm 2 — the runner is running something the database has never heard of. Unclaimed is
            // SUSPECT, not broken: it is usually somebody's work that a server restart lost track of,
            // which is exactly why it is a row a human reads rather than a thing anything reclaims.
            if (!byId.TryGetValue(runner.SessionId, out var row))
            {
                items.Add(new AttentionItemDto(
                    AttentionKind.SessionDisagreement,
                    AlertSeverity.Warning,
                    null,
                    runner.SessionId,
                    owner?.AgentId,
                    null,
                    owner?.AgentName ?? $"Unclaimed session {shortId}",
                    $"The runner is running session {shortId} and the database has no row for it.",
                    Excerpt(
                        $"Running since {started:u} as {where}"
                        + (runner.Adopted ? ", adopted from a previous runner." : ".")
                        + " Nothing in the database claims this session, so no supervisor, check-in or"
                        + " queue flush will ever reach it — but it may still be somebody's live work."
                        + " Read it before killing it."),
                    started,
                    null,
                    owner?.AgentId is null
                        ? [AttentionAction.KillSession]
                        : [AttentionAction.OpenAgent, AttentionAction.KillSession]));
                continue;
            }

            // Arm 1 — the database has written this session off while the runner still has it. This
            // is the shape that silently disables check-ins (a Failed parent row makes the dispatcher
            // stop delivering to it), so it is Error: something IS broken, and it is the DB row.
            if (!IsSettled(row.Status))
                continue;

            var downstream = deadSessions.Contains(runner.SessionId)
                ? " Any task listed above as DeadSession on this session is downstream of this one"
                  + " fact — those tasks are not dead, and retrying them would start a second agent"
                  + " alongside the one already running."
                : string.Empty;

            items.Add(new AttentionItemDto(
                AttentionKind.SessionDisagreement,
                AlertSeverity.Error,
                null,
                runner.SessionId,
                owner?.AgentId,
                null,
                owner?.AgentName ?? row.DefinitionName ?? $"Session {shortId}",
                $"The database says {row.Status} but the runner is still running session {shortId}.",
                Excerpt(
                    $"Running since {started:u} as {where}, in {row.Cwd}."
                    + downstream
                    + " The live process is evidence the database row is wrong; reconciliation"
                    + " re-adopts this shape, so open it before killing anything."
                    + (string.IsNullOrWhiteSpace(row.FailureReason)
                        ? string.Empty
                        : $" The row's recorded reason: {row.FailureReason}")),
                row.EndedAt ?? started,
                null,
                [AttentionAction.OpenAgent, AttentionAction.KillSession]));
        }

        return items;
    }

    /// <summary>
    /// The runner's own list, or null when it could not answer. Null is the only way this projection
    /// says "nobody asked" — it must never be confused with an empty list, which is the far stronger
    /// claim that nothing disagrees.
    /// </summary>
    private async Task<IReadOnlyList<SessionRunnerSessionDto>?> TryListRunnerSessionsAsync(CancellationToken ct)
    {
        try
        {
            return await _runnerClient.ListAsync(ct);
        }
        // An HttpClient timeout arrives as a TaskCanceledException with NOTHING cancelled, so the
        // token has to be consulted before an OCE may be treated as shutdown.
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            _logger.LogDebug(
                ex, "The session runner did not answer the attention sweep; runner-derived conditions "
                + "are omitted from this response");
            return null;
        }
    }

    /// <summary>Runner clocks are UTC; a round-trip that lost the marker must not shift the row.</summary>
    private static DateTime Utc(DateTime value) => value.Kind switch
    {
        DateTimeKind.Utc => value,
        DateTimeKind.Local => value.ToUniversalTime(),
        _ => DateTime.SpecifyKind(value, DateTimeKind.Utc),
    };

    // ---- shared lookups --------------------------------------------------------------------------

    /// <summary>Whose session this is, as far as the database can say.</summary>
    private sealed record SessionOwner(Guid? AgentId, string? AgentName);

    /// <summary>
    /// Session → owning agent, by BOTH routes, because two kinds of session exist: a standing agent
    /// owns its session through <c>PersistentSessionId</c> (a string column, hence the "D" keys), and
    /// a delegate's session is named only by the task that dispatched it. Neither route is queried
    /// through <c>AgentSessions</c>, so this answers for a runner session with no session row at all
    /// — which is precisely the case <see cref="AttentionKind.SessionDisagreement"/>'s second arm is.
    /// </summary>
    private async Task<Dictionary<Guid, SessionOwner>> ResolveSessionOwnersAsync(
        IReadOnlyCollection<Guid> sessionIds, CancellationToken ct)
    {
        var owners = new Dictionary<Guid, SessionOwner>();
        if (sessionIds.Count == 0)
            return owners;

        var ids = sessionIds.Distinct().ToList();
        var keys = ids.Select(id => id.ToString("D")).ToList();

        var standing = await _db.Agents.AsNoTracking()
            .Where(a => a.PersistentSessionId != null && keys.Contains(a.PersistentSessionId))
            .Select(a => new { a.Id, a.Name, a.PersistentSessionId })
            .ToListAsync(ct);
        foreach (var agent in standing)
        {
            if (Guid.TryParse(agent.PersistentSessionId, out var sessionId))
                owners.TryAdd(sessionId, new SessionOwner(agent.Id, agent.Name));
        }

        var delegates = await _db.AgentTasks.AsNoTracking()
            .Where(t => t.AgentSessionId != null
                && ids.Contains(t.AgentSessionId!.Value)
                && t.AgentId != null)
            .Select(t => new { SessionId = t.AgentSessionId!.Value, AgentId = t.AgentId!.Value, t.AgentName })
            .ToListAsync(ct);
        foreach (var group in delegates.GroupBy(t => t.SessionId))
        {
            // The standing agent wins: it OWNS the session, where a task merely ran in one.
            var first = group.First();
            owners.TryAdd(group.Key, new SessionOwner(first.AgentId, first.AgentName));
        }

        return owners;
    }

    /// <summary>
    /// Rolled-up spend per listed task. Reuses <see cref="AgentTaskService.IsDescendantOf"/> rather
    /// than re-deriving the walk — two answers to "what has this run cost" would eventually differ,
    /// and the board's figure is the one an operator has already learned to read.
    /// </summary>
    private async Task<Dictionary<Guid, decimal>> LoadSubtreeCostsAsync(
        IReadOnlyList<AgentTask> subjects, CancellationToken ct)
    {
        if (subjects.Count == 0)
            return [];

        var rootIds = subjects.Select(t => t.RootTaskId).Distinct().ToList();
        var family = await _db.AgentTasks.AsNoTracking()
            .Where(t => rootIds.Contains(t.RootTaskId))
            .ToListAsync(ct);
        var byRoot = family.GroupBy(t => t.RootTaskId).ToDictionary(g => g.Key, g => (IReadOnlyList<AgentTask>)[.. g]);

        return subjects.GroupBy(t => t.RootTaskId)
            .SelectMany(g => AgentTaskCostWalk.Calculate([.. g], byRoot.GetValueOrDefault(g.Key) ?? []))
            .ToDictionary(p => p.Key, p => p.Value);
    }

    /// <summary>
    /// What the last check on each task said — the interpreter's own reading when one is stored
    /// (CARD-0035 slice 5), otherwise the tail of the digest.
    ///
    /// <para>The reading WINS whenever it exists, and that is the whole point of slice 5: the digest
    /// tail is deterministic and always present, but it is six lines of <c>commits=3 changed=1</c>
    /// that a human still has to interpret, while the specialist has already done exactly that job at
    /// exactly this altitude. Before the reading was stored the best explanation the system produced
    /// was thrown away — it reached the caller's note and an uncorrelated task row, neither of which
    /// this projection can query.</para>
    ///
    /// <para>Absence is not a degradation to report: a check that ran before slice 5, or one whose
    /// interpreter was busy, simply falls back to the same digest tail v1 always showed.</para>
    /// </summary>
    private async Task<Dictionary<Guid, CheckExplanation>> LoadLatestCheckDigestsAsync(
        IReadOnlyList<AgentTask> subjects, CancellationToken ct)
    {
        var explanations = new Dictionary<Guid, CheckExplanation>();
        if (subjects.Count == 0)
            return explanations;

        var ids = subjects.Select(t => t.Id).Distinct().ToList();
        var events = await _db.AgentTaskEvents.AsNoTracking()
            .Where(e => ids.Contains(e.AgentTaskId) && e.Type == AgentTaskEventType.Check)
            .Select(e => new { e.AgentTaskId, e.Detail, e.At })
            .ToListAsync(ct);

        foreach (var group in events.GroupBy(e => e.AgentTaskId))
        {
            var latest = group.OrderByDescending(e => e.At).First();

            if (AgentTaskCheckService.TryReadInterpretation(latest.Detail) is { } reading)
            {
                explanations[group.Key] = new CheckExplanation(Excerpt(reading), FromInterpreter: true);
                continue;
            }

            var tail = Tail(latest.Detail, CheckDigestTailLines);
            if (!string.IsNullOrWhiteSpace(tail))
                explanations[group.Key] = new CheckExplanation(tail, FromInterpreter: false);
        }

        return explanations;
    }

    /// <summary>
    /// The last check's explanation and where it came from. The provenance is carried rather than
    /// inferred because the two read completely differently: one is a specialist's judgement and the
    /// other is raw counters, and a row that labelled counters as a reading would be claiming
    /// somebody looked when nobody did.
    /// </summary>
    private sealed record CheckExplanation(string Text, bool FromInterpreter);

    /// <summary>
    /// CARD-1151 D-3. The Overdue row for an unresolved boot episode: detection and an operator
    /// decision, never a promised outcome. Warning until the operator threshold, Error from it
    /// (inclusive). Actions are OpenDrawer, Reply and Cancel; ordinary task controls supply an
    /// explicit Retry, and there is no Escalate, because nothing escalates or reclaims the seat
    /// on its own. Every time shown is derived from the prompt's own timestamp, so the row reads
    /// the same after a restart. The prompt line is that sequence, timestamp and age, plus the
    /// absence of a qualifying model reply; the text is not matched to the intended request, so the line is
    /// not a delivery verdict (CARD-1160). The evidence is one fact per line and is not excerpted: the
    /// operator sentence comes first and the due times and later breaches must all survive.
    /// </summary>
    private AttentionItemDto BootStallItem(
        AgentTask task, BootStallFacts boot, DateTime now, CheckExplanation? digest, decimal? cost)
    {
        var stage = BootStallPolicy.DueStage(boot, now);
        var age = Duration(now - boot.PromptAt);
        var headline = stage switch
        {
            BootStallPolicy.Stage.NeedsOperator =>
                $"Boot stall needs an operator decision: no model reply {age} after the prompt.",
            BootStallPolicy.Stage.Detected =>
                $"Boot stall detected: no model reply {age} after the prompt.",
            _ => $"Boot prompt unanswered: no model reply {age} after the prompt yet.",
        };

        var lines = new List<string>
        {
            "Inspect the session, then choose: keep waiting, reply, or explicitly cancel or retry the task.",
            "Detection only: the session keeps running and keeps its seat; nothing is stopped, typed "
            + "or reassigned automatically, and no deadline ends this episode.",
            $"Prompt #{boot.PromptSequence} at {boot.PromptAt:u}, {age} ago; no qualifying model reply since.",
            boot.BootDueAt is DateTime bootDue
                ? $"Boot notice due {bootDue:u}."
                : "Boot notice disabled (BootModelWaitDeadlineMinutes <= 0).",
            $"Operator decision due {boot.OperatorDueAt:u}.",
        };
        var modelWait = _delegation.ModelWaitDeadlineMinutes;
        if (modelWait > 0 && now >= boot.PromptAt.AddMinutes(modelWait))
        {
            lines.Add($"The general {modelWait}-minute model-wait deadline passed "
                + $"{boot.PromptAt.AddMinutes(modelWait):u}; it does not end a boot episode.");
        }

        var ceiling = TaskDeadlinePolicy.CeilingMinutes(_delegation, task.Role);
        if (ceiling > 0 && task.DispatchedAt is DateTime dispatched && now >= dispatched.AddMinutes(ceiling))
        {
            lines.Add($"The {ceiling}-minute ceiling for role {task.Role} passed "
                + $"{dispatched.AddMinutes(ceiling):u}; it does not end a boot episode.");
        }

        return new AttentionItemDto(
            AttentionKind.Overdue,
            stage == BootStallPolicy.Stage.NeedsOperator ? AlertSeverity.Error : AlertSeverity.Warning,
            task.Id,
            task.AgentSessionId,
            task.AgentId,
            null,
            task.Title,
            headline,
            WithCheck(string.Join("\n", lines), digest),
            boot.PromptAt,
            cost,
            [AttentionAction.OpenDrawer, AttentionAction.Reply, AttentionAction.Cancel]);
    }

    // ---- text ------------------------------------------------------------------------------------

    private static string Evidence(string primary, CheckExplanation? check) =>
        WithCheck(Excerpt(primary), check);

    private static string WithCheck(string head, CheckExplanation? check)
    {
        if (check is null || string.IsNullOrWhiteSpace(check.Text))
            return head;

        var label = check.FromInterpreter ? "The last check read it as:" : "Last check:";
        return string.IsNullOrWhiteSpace(head)
            ? $"{label}\n{check.Text}"
            : $"{head}\n\n{label}\n{check.Text}";
    }

    private static string Excerpt(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return string.Empty;
        var flat = text.ReplaceLineEndings("\n").Trim();
        return flat.Length <= EvidenceChars ? flat : flat[..EvidenceChars] + "…";
    }

    private static string Tail(string? text, int lines)
    {
        if (string.IsNullOrWhiteSpace(text))
            return string.Empty;
        var all = text.ReplaceLineEndings("\n")
            .Split('\n')
            .Where(l => !string.IsNullOrWhiteSpace(l))
            .ToList();
        var kept = all.Count <= lines ? all : all.Skip(all.Count - lines).ToList();
        return Excerpt(string.Join("\n", kept));
    }

    /// <summary>
    /// CARD-0547 D-5. One item per line, most important first, deliberately NOT excerpted to
    /// <see cref="EvidenceChars"/>: the recipe and the abandon request are the actionable tail.
    /// </summary>
    private static string CommitRecoveryEvidence(Guid taskId, CommitRecoveryObligations.Pending p, TimeSpan hold) =>
        string.Join("\n",
            $"obligation {p.EventId:D}",
            $"settlement {p.Settlement}",
            CommitRecoveryObligations.Recipe(taskId, p.Settlement),
            hold > TimeSpan.Zero ? $"hold expires {p.StartedAt + hold:O}" : "hold disabled",
            $"to discard: POST /api/agent-tasks/{taskId:D}/retry {{\"abandonCommitRecovery\":true}}");

    private static string Duration(TimeSpan span)
    {
        if (span < TimeSpan.Zero)
            span = TimeSpan.Zero;
        return span.TotalHours >= 1
            ? $"{(int)span.TotalHours}h{span.Minutes:00}m"
            : $"{(int)span.TotalMinutes}m";
    }

    /// <summary>
    /// CARD-1082 D-7. Held and Pending debt only. Ready and Superseded are not loaded.
    /// Fresh Pending is filtered by <see cref="SettlementSyncDebtAttention.Build"/>.
    /// </summary>
    private async Task<List<AttentionItemDto>> BuildSettlementSyncDebtItemsAsync(DateTime now, CancellationToken ct)
    {
        var debts = await _db.AgentTaskSyncDebts.AsNoTracking()
            .Where(d => d.State == AgentTaskSyncDebtState.Held || d.State == AgentTaskSyncDebtState.Pending)
            .ToListAsync(ct);
        if (debts.Count == 0)
            return [];
        var taskIds = debts.Select(d => d.TaskId).Distinct().ToArray();
        var tasks = await _db.AgentTasks.AsNoTracking().Where(t => taskIds.Contains(t.Id)).ToListAsync(ct);
        return SettlementSyncDebtAttention.Build(debts, tasks, now, _delegation).ToList();
    }
}
