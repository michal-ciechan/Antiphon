using System.Text.Json.Serialization;
using Antiphon.Server.Domain.Enums;

namespace Antiphon.Server.Application.Dtos;

/// <summary>
/// Create a delegated task. Sent by the delegate script (agent-invoked) or the UI (manual) — the
/// caller's identity comes from the bearer token, never from the body, so a caller cannot claim to
/// be someone else's parent.
/// </summary>
public sealed partial record CreateAgentTaskRequest(
    string Goal,
    string? Title = null,
    AgentTaskKind Kind = AgentTaskKind.Worker,
    AgentTaskRole Role = AgentTaskRole.Custom,
    /// <summary>Explicit tier override; null takes the role policy's tier.</summary>
    AgentModelLevel? ModelLevel = null,
    /// <summary>
    /// WHICH AGENT PROGRAM runs it (CARD-0084). Null takes the role policy's <c>Kind</c>, which
    /// ships unset — so an omitted value is <see cref="AgentKind.ClaudeCode"/> and nothing about an
    /// existing caller changes. Only <c>ClaudeCode</c>, <c>Grok</c>, and <c>Codex</c> are accepted
    /// (<see cref="Services.AgentTaskService.DelegatableKinds"/>), and only a Worker may be
    /// <c>Grok</c> or <c>Codex</c>.
    /// </summary>
    AgentKind? AgentKind = null,
    /// <summary>
    /// Null = the server's fresh default (CARD-0644): a fresh Worker or Orchestrator gets its own
    /// Worktree and task branch, whatever its role or directory, and a directory that is not a git
    /// repository is refused rather than silently shared. An existing-agent selection (agent,
    /// agentId, followUpOnTask) keeps that agent's checkout. An explicit value is always honoured —
    /// with a warning when it puts an orchestrator in its caller's directory.
    /// </summary>
    WorkspaceMode? Workspace = null,
    /// <summary>Run somewhere else — another repo, another checkout. Null inherits the caller's.</summary>
    string? WorkingDirectory = null,
    string? Scope = null,
    string? MergeTargetRef = null,
    Guid? AgentId = null,
    /// <summary>
    /// Arm the PreToolUse deny hook in an orchestrator's worktree (blocks direct Edit/Write —
    /// "delegate this instead"). Null follows <c>Delegation:OrchestratorDenyHookEnabled</c>.
    /// </summary>
    bool? DenyDirectEdits = null,
    /// <summary>
    /// Follow-up: run this on the SAME agent that ran the given task (full guid or 8-char short
    /// id), keeping its context. The task inherits that agent's directory and tier; it waits in
    /// the queue while the agent is still busy. If that agent has retired (or the prior task never
    /// ran on one), creation degrades to a fresh delegate with the settled task's context prefixed
    /// to its goal.
    /// </summary>
    string? FollowUpOnTask = null,
    /// <summary>
    /// Roughly how long the caller expects this to take (1..1440 minutes). Null takes
    /// <c>Delegation:DefaultExpectedMinutes</c>. It schedules the first check-in and NOTHING else —
    /// it is a hint, never a deadline, and no code path fails or escalates a task for running past
    /// it (CARD-0047).
    /// </summary>
    int? ExpectedMinutes = null,
    /// <summary>
    /// Bypass the CARD-0136 subscription-quota launch gate. Default false: a fresh low
    /// reading refuses create with 409 <c>subscription_quota_low</c>. Re-send the same
    /// request with this true to queue anyway; the warning is recorded on the task.
    /// </summary>
    bool IgnoreSubscriptionQuota = false,
    /// <summary>
    /// Bypass the CARD-0309 create-time 409 <c>model_disabled</c>. Default false. True
    /// queues the task anyway; the dispatcher still skips it until the hold clears.
    /// Start never honours this flag — there is no spawn-into-a-held-model switch.
    /// </summary>
    bool IgnoreModelDisabled = false,
    /// <summary>
    /// Overlay applied when this task's process is launched (CARD-0106). Persisted on the
    /// task row so async dispatch and a task-session relaunch re-apply it. ANTIPHON_* names
    /// are refused 422. A non-empty overlay excludes the task from warm-pool reuse (reuse
    /// launches no process, so the overlay could never apply). Combined with
    /// <see cref="FollowUpOnTask"/> is refused 422 — a follow-up continues an existing
    /// process. Does not cascade to child tasks; blanket a subtree with a project default.
    /// </summary>
    IReadOnlyDictionary<string, string>? LaunchEnvOverride = null,
    /// <summary>
    /// LLM-routing values visible only in the caller's live process environment (CARD-0263 S3).
    /// The server keeps only configured inheritance names and prefers this snapshot over its
    /// reconstruction from the caller's stored Antiphon layers. This is not a launch override:
    /// it keeps the inherited merge position and warm-pool semantics.
    /// </summary>
    IReadOnlyDictionary<string, string>? InheritedLlmEnv = null,
    /// <summary>
    /// The card this work is against (CARD-0040), as a guid or any identifier shape
    /// the card command accepts (<c>CARD-0040</c>, <c>card-40</c>, <c>#40</c>, <c>40</c>). Omitted,
    /// the binding is derived: the parent / followed-up task's card, else the FIRST
    /// <c>CARD-nnnn</c> in the title. An EXPLICIT value that resolves to no card is a 422 — a
    /// binding the caller asked for and silently did not get is worse than none.
    /// </summary>
    string? Card = null,
    /// <summary>
    /// Run this task ON an existing STANDING agent (CARD-0291), referenced the way a caller types
    /// it: a guid, an exact slug, or a case-insensitive exact name. Neither name nor slug is unique
    /// in the schema, so a reference that binds nothing or more than one agent is a 422 naming the
    /// candidates — an explicit value that silently binds the wrong thing is worse than a refusal
    /// (same argument as <see cref="Card"/>). A pool delegate is refused too (that population is
    /// <see cref="FollowUpOnTask"/>'s job), as is a disagreeing <see cref="AgentId"/> or combining
    /// with <see cref="FollowUpOnTask"/>. The resolved id feeds the CARD-0140 pin path unchanged:
    /// kind is inherited, the task queues while the agent is busy, and the caller gets the normal
    /// completion note when it settles.
    /// </summary>
    string? Agent = null,
    /// <summary>
    /// Ignore the CARD-0305 routing pin for THIS create. Default false: a request that disagrees
    /// with a <c>Required</c> pin is refused 409 <c>routing_pin_conflict</c>. True proceeds with
    /// what the caller asked for and leaves the pin standing — it is one-shot, never a clear.
    /// Entirely distinct from <see cref="IgnoreModelDisabled"/>: this one is about which model
    /// SHOULD run this card+role, that one about whether the model MAY run at all.
    /// </summary>
    bool IgnoreRoutingPin = false,
    /// <summary>
    /// Caller-declared hardness (CARD-0090). When set, kind/level are chosen by walking the
    /// matching complexity chain. Combined with an explicit <see cref="AgentKind"/> or
    /// <see cref="ModelLevel"/> is 422 — an explicit pair is never silently rerouted.
    /// Combined with <see cref="IgnoreModelDisabled"/> is 422: a chain skips a held candidate.
    /// </summary>
    TaskComplexity? Complexity = null,
    /// <summary>
    /// When the chain is exhausted, 409 <c>routing_exhausted</c> instead of inserting a
    /// Blocked task (CARD-0090). Default false: Blocked-for-a-human is the durable decision
    /// request so an orchestrator cannot guess a kind.
    /// </summary>
    bool RefuseIfExhausted = false,
    /// <summary>
    /// Bypass the CARD-0324 create-time 409 <c>provider_sign_in_required</c>. Default false:
    /// a registry-Grok create whose <c>GROK_HOME</c> has no usable session is refused.
    /// True queues the task; the dispatcher still fails it if the store is empty at launch.
    /// For the operator who is about to run <c>grok login</c> and wants the task queued.
    /// </summary>
    bool AllowUnauthenticatedProvider = false,
    /// <summary>
    /// CARD-0294 S1. The caller's own words for what this task is already authorised to do.
    /// Trimmed, at most 2 000 characters. Injected into the child's brief so it does not stop
    /// to ask for a go-ahead this already grants, and replayed by <c>POST …/continue</c>.
    /// </summary>
    string? Authority = null,
    /// <summary>
    /// CARD-0369. Refused. <c>true</c> is 422 <c>auto_continue_not_available</c>.
    /// The flag is not stored. When a task blocks on a question, use continue or reply.
    /// </summary>
    bool AutoContinue = false,
    /// <summary>
    /// Bypass the CARD-0147 create-time 409 <c>concurrency_limit</c> for LegacyOpen open caps
    /// only. Default false. True queues that one request and records a Warning; it does not
    /// raise <see cref="Settings.DelegationSettings.MaxConcurrentTasks"/>, does not lift a queued
    /// bound, and does not lift SeparateQueues queue or running limits. <c>canOverride=false</c>
    /// on the 409 is authoritative. The flag is not stored on the accepted row.
    /// </summary>
    bool IgnoreConcurrencyLimit = false,
    /// <summary>
    /// CARD-0272. Which landing-step question this task answers (Rebase/Verify/Cleanup/Review/
    /// FollowUp/Deploy). Null takes the role default (Review, Test→Verify, Merge→Rebase, Deploy;
    /// a <see cref="FollowUpOnTask"/> → FollowUp). Distinct from <see cref="Role"/> / CARD-0146
    /// pipeline seats. An unknown name is 422.
    /// </summary>
    OrchestrationStage? Stage = null,
    Guid? SourceLandingOperationId = null,
    /// <summary>
    /// CARD-0407. Optional caller-declared internal-decision grants. Empty/null is absent.
    /// Server provenance fields supplied here are rejected.
    /// </summary>
    InternalDecisionPolicyRequest? InternalDecisionPolicy = null,
    /// <summary>
    /// CARD-0499. Full GUID of the original Code/Worktree landing owner this repair is attributed
    /// against. Callers cannot supply an evidence directory, remote URL or baseline SHA.
    /// </summary>
    Guid? RepairSourceTaskId = null,
    /// <summary>
    /// CARD-0527. Never, Always, or Agent. Null inherits from the project, then
    /// <c>Delegation:CommitOnSettle</c>. Anything else is 422. <c>scripts/antiphon delegate create --no-commit</c>
    /// sends Never; Always and Agent are API-only in this card.
    /// </summary>
    string? CommitOnSettle = null,
    /// <summary>
    /// CARD-0544 D-1. Final or Interim, Code/Review only. Omitted on Code/Review is Final; any
    /// explicit value on another role is refused. Interim needs the card's role policy, a full
    /// baseline, a committed selection reference and a ready backstop.
    /// </summary>
    [property: System.Text.Json.Serialization.JsonConverter(typeof(VerificationRoundConverter))]
    VerificationRound? VerificationRound = null,
    /// <summary>CARD-0544 D-2. Full GUID of the original Code landing owner an Interim round verifies.</summary>
    Guid? VerificationSubjectTaskId = null,
    /// <summary>CARD-0544 D-2. Full GUID of the full-scope delegate Review outcome the Interim is baselined on.</summary>
    Guid? VerificationBaselineOutcomeId = null,
    /// <summary>CARD-0544 D-3. Committed selection-table reference; validated against the authorized repository.</summary>
    VerificationSelectionReference? VerificationSelection = null,
    /// <summary>
    /// CARD-0604 D-15. Run this task on a phone-home session runner (<c>scripts/antiphon delegate create --runner</c>).
    /// Null is the desktop. Only the configured <c>PhoneHomeRunner:AllowedRunnerId</c> is admitted,
    /// and only for a Worktree workspace with a Grok kind and no pin, OnAgent, Shared, ReadOnly or
    /// SourceLanding: everything else has no remote shape yet, and a 422 at create is better than
    /// a task that queues forever. The desktop worktree is still created and still canonical; the
    /// runner gets a mirror of the pushed branch.
    /// <para>CARD-0659 D-1: three input states. Null/blank means automatic — a fresh
    /// runner-compatible Worktree task takes <c>Delegation:DefaultRunnerId</c> when that runner is
    /// dispatch-eligible, else the desktop with a recorded reason. The reserved <c>local</c>
    /// (any case; <c>scripts/antiphon delegate create --runner local</c>) is an explicit desktop request and is stored as null.
    /// Any other value is an explicit runner: never replaced by the default, never fallen back.
    /// At most 64 characters, no control characters.</para>
    /// </summary>
    string? RunnerId = null,
    /// <summary>
    /// CARD-0613 D-1. The commit-ish this task's OWN fresh worktree branch is cut at
    /// (<c>scripts/antiphon delegate create --start-ref</c>). Continuing a sibling's work is a dispatch parameter, not
    /// free-text <c>git checkout -B</c> prose in a goal. Requires an explicitly requested Worktree
    /// with no agent pin, follow-up, <see cref="RepairSourceTaskId"/> or
    /// <see cref="SourceLandingOperationId"/> — those already carry authoritative structured bases.
    /// Recorded as <see cref="Domain.Entities.AgentTask.WorktreeBaseRequestedRef"/> and resolved
    /// once, at provisioning; it never sets <see cref="MergeTargetRef"/> and never takes over the
    /// sibling's branch. At most 300 characters, no outer whitespace, control characters or a
    /// leading <c>-</c>; anything else is 422 <c>worktree_start_ref_invalid</c>.
    /// </summary>
    string? WorktreeBaseRequestedRef = null,
    /// <summary>
    /// CARD-0710. Omitted inherits the card or follow-up. Explicit Any resets to Any.
    /// </summary>
    RequiredPlatform? RequiredPlatform = null,
    string? WorktreeBaseTask = null,
    bool FreshWorktree = false,
    /// <summary>
    /// CARD-0824 S1 (<c>scripts/antiphon delegate create --cold-workspace</c>): the workspace slot lease also wipes native build output.
    /// Omitted when false so a default request serializes, and its handoff digest hashes, as before the field.
    /// </summary>
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    bool WorkspaceColdReset = false,
    /// <summary>
    /// CARD-2526 (<c>scripts/antiphon delegate create --review-subject</c>). Full GUID of the Code/Debug Worktree landing owner
    /// this Review's evidence may bind to, and the only one. Needs a fresh Worker Review Worktree with a start ref or base task,
    /// the same project and card as the subject; refused 422 <c>review_subject_mode</c>, <c>review_subject_not_found</c> or
    /// <c>review_subject_invalid</c>. Omitted when null so a request without it serializes as before the field.
    /// </summary>
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    Guid? ReviewSubjectTaskId = null,
    /// <summary>
    /// CARD-2140 S3b-3 (<c>scripts/antiphon delegate create --own-worktree</c>): keep the task on its own checkout instead of a
    /// reusable desktop slot. Omitted when false so a default request serializes, and its handoff digest hashes, as before the field.
    /// </summary>
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    bool OwnWorktree = false,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    bool MayPushMaster = false);

/// <summary>
/// CARD-0544 D-3. A committed <c>docs/**/*.md</c> selection table: repository-relative path, full
/// commit object ID and the section anchor. Only this object enters the API, never a host path.
/// </summary>
public sealed record VerificationSelectionReference(
    string? ArtifactPath,
    string? ArtifactCommitSha,
    string? Section);

/// <summary>
/// CARD-0544. The commissioned ordinary-verification profile of a task, as the status surfaces
/// show it. <see cref="FinalReviewPending"/> is true for every Interim round: its deferred ordinary
/// work is owed by a later Final Review, never discharged by the Interim itself.
/// </summary>
public sealed record VerificationProfileDto(
    int Version,
    VerificationRound Round,
    Guid? SubjectTaskId,
    Guid? BaselineOutcomeId,
    string? BaselineReviewedSha,
    VerificationSelectionReference? Selection,
    bool FinalReviewPending,
    bool OwnerRequiresFinalReview,
    string? HoldReason,
    DateTime? ReadinessRecordedAt);

public sealed record AgentTaskSummaryDto(
    Guid Id,
    Guid RootTaskId,
    Guid? ParentTaskId,
    int Depth,
    string Title,
    AgentTaskKind Kind,
    AgentTaskRole Role,
    /// <summary>Which agent program ran (or will run) it — ClaudeCode unless the caller chose Grok.</summary>
    AgentKind AgentKind,
    AgentModelLevel ModelLevel,
    AgentModelLevel? EscalatedFrom,
    AgentTaskStatus Status,
    WorkspaceMode Workspace,
    string WorkingDirectory,
    string? RepoPath,
    /// <summary>Where a Worktree task actually runs — the throwaway checkout, branch included.</summary>
    string? WorktreePath,
    string? WorktreeBranch,
    string? Scope,
    /// <summary>Areas the task actually touched, filled at settlement (CARD-0063 S4).</summary>
    string? ObservedScope,
    Guid? AgentId,
    /// <summary>The delegate that ran (or is running) the work — the board chip names it.</summary>
    string? AgentName,
    Guid? AgentSessionId,
    int Attempt,
    DateTime CreatedAt,
    DateTime? DispatchedAt,
    DateTime? CompletedAt,
    DateTime? ReadAt,
    string? DeliverablePath,
    string? DeliverableRef,
    /// <summary>Non-null when an unbound-session recovery, rather than an observed finish, settled the task.</summary>
    DateTime? RecoveredAt,
    /// <summary>UNCACHED input only — add the two cache counters for a human "tokens in".</summary>
    long TokensIn,
    /// <summary>Cached prefix re-read per turn, priced at ~0.1x input. Dominates an agentic session.</summary>
    long CacheReadTokens,
    long CacheCreationTokens,
    long TokensOut,
    decimal CostUsd,
    /// <summary>
    /// 0 means the figure predates the CARD-0023 pricing fix (cache reads billed as fresh input,
    /// stale rates) and is roughly 10x high. The UI labels those rather than passing them off as
    /// current — the per-root ceiling still sums them.
    /// </summary>
    int CostPricingVersion,
    /// <summary>Rolled-up spend for this task and everything under it — what the board chip shows.</summary>
    decimal SubtreeCostUsd,
    int ChildCount,
    /// <summary>
    /// The caller's declared duration hint in minutes (CARD-0047). Never a deadline — a task past
    /// it is not late, it is just past the point where the first check-in was scheduled.
    /// </summary>
    int ExpectedDurationMinutes,
    /// <summary>When the next scheduled check-in is due; null means this task is never checked.</summary>
    DateTime? NextCheckAt,
    int CheckCount,
    /// <summary>A land is wanted and has not reached an outcome (CARD-0331). Null when none is pending.</summary>
    DateTime? LandRequestedAt = null,
    /// <summary>When the current land attempt started git work. Null while queued or held.</summary>
    DateTime? LandStartedAt = null,
    /// <summary>How many times this land request started git work.</summary>
    int LandAttempt = 0,
    /// <summary>The card this task's work is against (CARD-0040); null when nothing bound.</summary>
    Guid? CardId = null,
    /// <summary>Denormalised at read time so a row can name its card without a second request.</summary>
    string? CardIdentifier = null,
    /// <summary>
    /// How the stored report was classified at settlement (CARD-0159). <c>Legacy</c> on every
    /// pre-existing row; a new settlement is <c>Marked</c> / <c>UnmarkedAfterNudge</c> /
    /// <c>QuestionHeuristic</c> / <c>FinalMessageMissing</c> / <c>Exempt</c>.
    /// </summary>
    AgentTaskReportEvidence ReportEvidence = AgentTaskReportEvidence.Legacy,
    /// <summary>
    /// CARD-0090. Non-null when this task's kind/level was chosen by a complexity chain.
    /// </summary>
    TaskComplexity? Complexity = null,
    /// <summary>
    /// When the caller last answered this task (CARD-0348). Null until the first reply.
    /// Trailing so no positional constructor call moves.
    /// </summary>
    DateTime? RepliedAt = null,
    /// <summary>CARD-0515. Stored project, else the bound card's board project.</summary>
    Guid? ProjectId = null,
    string? ProjectName = null,
    /// <summary>CARD-0515. Bound card's board only; card-less rows stay null.</summary>
    Guid? BoardId = null,
    string? BoardName = null,
    /// <summary>CARD-0515. <c>Task</c>, <c>Card</c>, or <c>None</c> (unscoped).</summary>
    AgentTaskScopeSource ScopeSource = AgentTaskScopeSource.None,
    RequiredPlatform RequiredPlatform = RequiredPlatform.Any,
    string? RunnerId = null,
    RequirementSource RequirementSource = RequirementSource.Default,
    string? ObservedPlatform = null,
    long? RunnerDefaultsRevision = null,
    RunnerSelectionSource? RunnerSelectionSource = null,
    /// <summary>
    /// CARD-0491. Null when this response is not an interrupt request.
    /// <c>written</c>, <c>already-sent</c>, <c>refused:&lt;reason&gt;</c>, or <c>not-confirmed:&lt;outcome&gt;</c>.
    /// </summary>
    string? InterruptWritten = null,
    /// <summary>
    /// CARD-0491. Separate from <see cref="InterruptWritten"/>. <c>pending</c> until the queue
    /// row's verdict is a transcript-confirmed UserPrompt, then <c>delivered</c>.
    /// </summary>
    string? RefinementDelivered = null,
    /// <summary>
    /// CARD-1009. The linked session's persisted <c>EffectiveModelId</c>. Null when the task
    /// has no session or that session recorded none. The chip prefers it over the current
    /// tier alias only when the two differ.
    /// </summary>
    string? EffectiveModelId = null,
    /// <summary>
    /// Explicit delegatable alias stored on the task. Null keeps the tier ladder.
    /// </summary>
    string? RequestedModelAlias = null)
{
    /// <summary>GitHub #235: the person who requested the task (code-host login); omitted for tasks without one.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? OwnerLogin { get; init; }

    /// <summary>Count at settlement. Absent for live attempts and when no refinement was evaluated.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? UndeliveredRefinements { get; init; }
}

/// <summary>CARD-0515. Echo of the list/summary scope the caller selected.</summary>
public sealed record AgentTaskScopeEchoDto(
    Guid? ProjectId,
    string? ProjectName,
    Guid? BoardId,
    string? BoardName,
    string Unscoped);

public sealed record AgentTaskExcludedByProjectDto(
    Guid ProjectId,
    string? ProjectName,
    int Count);

public sealed record AgentTaskListExcludedDto(
    int Total,
    int Unscoped,
    IReadOnlyList<AgentTaskExcludedByProjectDto> ByProject);

/// <summary>
/// CARD-0515. Every <c>GET /api/agent-tasks</c> body. An omitted scope has
/// <see cref="Scope"/> null and a zero <see cref="Excluded"/> block.
/// </summary>
public sealed record AgentTaskListEnvelopeDto(
    AgentTaskScopeEchoDto? Scope,
    IReadOnlyList<AgentTaskSummaryDto> Items,
    AgentTaskListExcludedDto Excluded);

/// <summary>Fleet-wide counters for the delegations board, independent of its history window.</summary>
public sealed record AgentTaskListSummaryDto(
    int Active,
    int Blocked,
    int Runs,
    decimal TotalCostUsd,
    IReadOnlyDictionary<string, int> ByStatus);

public sealed record AgentTaskSessionDto(
    Guid SessionId, SessionStatus Status, bool Working, DateTime LastSeenAt,
    DateTime? EndedAt, DateTime? LastTranscriptAt)
{
    public int? BriefWaitingMinutes { get; init; }
    public bool BriefAttempted { get; init; }
}

/// <summary>
/// CARD-1610. Shared Failed-task session reading for task detail and attention.
/// <see cref="Summary"/> is either "Failed, session still Running: seat held" or
/// "session state unknown: release unconfirmed". <see cref="Activity"/> is Working, idle,
/// or unknown. <see cref="NoticeState"/> stays null until the notice ledger exists.
/// </summary>
public sealed record FailedTaskSessionFactsDto(
    string Summary,
    string Activity,
    Guid? TaskId,
    Guid? CardId,
    Guid? SessionId,
    string? FailureSource,
    string? NoticeState);

public sealed record AgentTaskWatchStatusDto(
    AgentTaskSummaryDto Summary,
    PipelineHandoffKind? NextStage,
    string? NextHandoff,
    int? VerdictAttempt,
    ProgressEvidenceDto? ProgressEvidence);

public sealed partial record AgentTaskDetailDto(
    AgentTaskSummaryDto Summary,
    string Goal,
    /// <summary>The delegate's final message, UNTOUCHED — forwarding may excerpt, this never does.</summary>
    string? Result,
    string? ResultFilePath,
    string? DeliverablePath,
    string? DeliverableRef,
    string? FailureReason,
    string? MergeTargetRef,
    IReadOnlyList<AgentTaskEventDto> Events,
    /// <summary>
    /// Machine-readable class of <see cref="FailureReason"/> when one was assigned (CARD-0256).
    /// Null on legacy and otherwise-unclassified failures.
    /// </summary>
    AgentTaskFailureCode? FailureCode = null,
    /// <summary>
    /// CARD-0033. Non-null iff <see cref="AgentTaskSummaryDto.Status"/> is Blocked: the isolated
    /// question, prior Q&amp;A rounds, and a bounded git progress snapshot. Null on every other
    /// status so non-Blocked drawers are unchanged.
    /// </summary>
    BlockedContextDto? Blocked = null,
    /// <summary>CARD-0294 S1. The caller's standing authority, or null when none was given.</summary>
    string? StandingAuthority = null,
    /// <summary>CARD-0294 S3 column. Create leaves this false. Historical rows may still be true; nothing continues a task from it.</summary>
    bool AutoContinueOnWait = false,
    /// <summary>
    /// CARD-0146: the parsed <c>next:</c> token. Null when the block was missing or unrecognised.
    /// </summary>
    PipelineHandoffKind? NextStage = null,
    /// <summary>CARD-0146: the parsed <c>handoff:</c> line, clipped at 400 characters.</summary>
    string? NextHandoff = null,
    /// <summary>CARD-0330: the distiller's text, when one ran. Null when the task was never distilled.</summary>
    string? DistilledResult = null,
    LandingEvidenceDto? Landing = null,
    LandRequestStatusDto? LandRequest = null,
    LegacyLandReceiptDto? LegacyLandReceipt = null,
    ReviewEvidenceDto? ReviewEvidence = null,
    Guid? SourceLandingOperationId = null,
    string? SourceLandingSha = null,
    string? VerificationCleanupResidue = null,
    Guid? VerificationCleanupSealId = null,
    long VerificationExecutionRevision = 0,
    bool VerificationDirectoryRemoved = false,
    bool VerificationRegistrationRemoved = false,
    bool VerificationBranchRemoved = false,
    IReadOnlyList<VerificationExecutionDetailDto>? VerificationExecutions = null,
    string? InternalDecisionPolicyJson = null,
    string? InternalDecisionPolicyHash = null,
    Guid? RepairSourceTaskId = null,
    ProgressEvidenceDto? ProgressEvidence = null,
    string? WorktreeBaseRequestedRef = null,
    string? WorktreeBaseRef = null,
    WorktreeBaseSource WorktreeBaseSource = WorktreeBaseSource.Unset,
    Guid? WorktreeBaseTaskId = null,
    string? WorktreeBaseSha = null,
    AgentTaskSessionDto? Session = null,
    CommitOnSettlePolicy? CommitOnSettle = null,
    string? CommitBaselineSha = null,
    /// <summary>CARD-0544. Null for historical and non-Code/Review tasks (never shown as Full).</summary>
    VerificationProfileDto? Verification = null,
    RequestedWorktreeBaseMode RequestedWorktreeBaseMode = RequestedWorktreeBaseMode.Auto,
    Guid? RequestedWorktreeBaseTaskId = null,
    string? WorktreeBaseBranch = null,
    string? WorktreeBasePreviewJson = null,
    IReadOnlyList<InternalDecisionQuestionHistoryDto>? InternalDecisionQuestions = null,
    TaskParkSyncDto? ParkSync = null,
    /// <summary>CARD-1082 D-7. Null when this attempt has no settlement sync debt row.</summary>
    TaskSyncDebtDto? SyncDebt = null,
    /// <summary>CARD-1610. Null unless this Failed task still has an unreleased session.</summary>
    FailedTaskSessionFactsDto? FailedSession = null,
    CeilingHoldDto? CeilingHold = null,
    IReadOnlyList<TaskSupervisionNoticeDto>? SupervisionNotices = null)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public TaskWorkspaceSlotDto? WorkspaceSlot { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool MayPushMaster { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? CorrectionWaiting { get; init; }
}

public sealed record TaskWorkspaceSlotDto(string SlotId, int? Generation, DateTime? ReleasedAt, Guid Revision);

public sealed record TaskSupervisionNoticeDto(Guid Id, string Purpose, string State, string? ReasonCode,
    int Attempt, Guid? RecipientSessionId, Guid? QueueMessageId, DateTime? ToldAt,
    long? ConfirmingPromptSequence, string? ReportDigest, string? ReportLink);

public sealed record CeilingHoldDto(Guid EpisodeId, DateTime HeldAt, int Attempt,
    DateTime SessionStartedAt, int InitialMinutes, string InitialSource, double NextCeilingMinutes,
    string? LastTranscriptKind, double? LastTranscriptAgeSeconds, string? PhaseKind,
    double? PhaseLimitMinutes, DateTime? PhaseDeadlineAt, bool CapReached, string Question);

public enum CeilingAction { Continue = 0, Extend = 1 }

/// <summary>Desktop source readiness is independent of the historical task verdict and release.</summary>
public sealed record TaskParkSyncDto(Guid ParkId, string State, string? SourceSha, string? ReasonCode,
    int Attempts, DateTime? NextAttemptAt, DateTime? SourceReadyAt);

/// <summary>
/// CARD-1082 D-7. The mutable debt row beside immutable <c>progressEvidence.remoteSync</c>.
/// Pending evidence with a null <see cref="AgentTaskDetailDto.SyncDebt"/> is a Blocked settlement.
/// </summary>
public sealed record TaskSyncDebtDto(
    Guid Id,
    string State,
    string? SourceSha,
    string? ConfirmedSha,
    string ReasonCode,
    int Attempts,
    DateTime? NextAttemptAt,
    DateTime? SourceReadyAt);

/// <summary>One accepted launch attempt for a sourced Mutation snapshot. Receipt bytes stay on the server.</summary>
public sealed record VerificationExecutionDetailDto(
    Guid ExecutionId,
    Guid SessionId,
    DateTime AcceptedStartedAt,
    DateTime? RunnerCallIntentAt,
    string? CustodyReason,
    string? ReceiptDigest,
    DateTime? ReceiptImportedAt,
    Guid? RunnerStoreId,
    bool HasReceipt);

/// <summary>Why a task is Blocked — CARD-0033. RoutingExhausted is CARD-0090, added after the original three.</summary>
public enum BlockedKind
{
    Question = 0,
    MergeConflict = 1,
    CostCeiling = 2,
    RoutingExhausted = 3,
    SubscriptionQuota = 4,
    RunnerSync = 5,
    ReportCompleted = 6,
}

/// <summary>Where an answer to a blocked delegate was typed (CARD-0033). Recorded on the Replied event.</summary>
public enum AnswerOrigin
{
    Web = 0,
    Cli = 1,
    Channel = 2,
    /// <summary>CARD-0294 S3: the harness replayed standing authority. Appended after Channel; do not renumber.</summary>
    Authority = 3,
}

/// <summary>Projection of a Blocked task: the question, isolated from the report that preceded it.</summary>
public sealed record BlockedContextDto(
    BlockedKind Kind,
    int Round,
    DateTime BlockedAt,
    string Question,
    string? Context,
    IReadOnlyList<BlockedRoundDto> PriorRounds,
    BlockedProgressDto? Progress,
    bool CanAnswer,
    string? CannotAnswerReason,
    Guid? MergeTaskId,
    /// <summary>CARD-0294 S2. Vocabulary word: <c>marked-blocked</c> / <c>question-line</c> / <c>waiting-unmarked</c>. Null on non-question blocks.</summary>
    string? Reason = null,
    /// <summary>CARD-0294 S1. The standing authority given at dispatch, or null.</summary>
    string? Authority = null,
    /// <summary>CARD-0294 S1. True when this is a question the parent can answer with <c>-Continue</c>.</summary>
    bool CanContinue = false,
    /// <summary>CARD-0294 S3. Historical once-only stamp, when a row has one. The server does not set it.</summary>
    DateTime? AutoContinuedAt = null);

/// <summary>POST /api/agent-tasks/{id}/continue (CARD-0294 S1).</summary>
public sealed record ContinueAgentTaskRequest(AnswerOrigin? Origin = null);

public sealed record BlockedRoundDto(
    int Round,
    string Question,
    DateTime AskedAt,
    string? Answer,
    DateTime? AnsweredAt,
    AnswerOrigin? AnsweredVia);

public sealed record BlockedProgressDto(
    string? Branch,
    IReadOnlyList<string> Commits,
    int? ChangedFiles,
    int? UntrackedFiles,
    string? LastCheckDigest,
    DateTime? LastCheckAt,
    string? Unavailable);

/// <summary>POST /api/agent-tasks/{id}/reroute (CARD-0090).</summary>
public sealed record RerouteAgentTaskRequest(AgentKind AgentKind, AgentModelLevel ModelLevel);

public sealed record AgentTaskEventDto(
    AgentTaskEventType Type,
    AgentModelLevel? ModelLevel,
    string Detail,
    DateTime At,
    Guid? LandingOperationId = null,
    LandPublicationOutcome? LandingPublication = null,
    LandCleanupStatus? LandingCleanup = null,
    LandOperationMode? LandingMode = null)
{
    // Internal correlation with ReportSettlementEvidence, never part of the timeline contract.
    internal Guid EventId { get; init; }
}

/// <summary>
/// What the delegate script gets back — enough to print, not enough to poll with. The warning is
/// shown to the CALLER at the moment of creation (an orchestrator sharing its caller's directory,
/// a directory that can't be isolated) — the timeline records it too, but nobody reads a timeline
/// before the collision happens.
/// </summary>
public sealed partial record AgentTaskCreatedDto(
    Guid Id, string ShortId, AgentTaskStatus Status, AgentModelLevel ModelLevel, string? Warning = null,
    /// <summary>The resolved agent kind — the script echoes it so a Grok delegate is never a surprise.</summary>
    AgentKind AgentKind = Domain.Enums.AgentKind.ClaudeCode,
    /// <summary>
    /// True when this task's report will NOT be routed back to anybody — <c>ReplyTo == None</c>,
    /// which is every token-less caller (CARD-0020 S1): no token means no parent task and no parent
    /// session, so there is nowhere for the completion note to go and the result only ever lands on
    /// the board. That was previously stated ONLY in a comment on the endpoint, so a shell caller
    /// pasting a <c>curl</c> learned it by never receiving the report. Said here, at creation, it
    /// is the one moment the caller can still decide to send a token instead.
    /// </summary>
    bool NoReplyRouting = false,
    /// <summary>
    /// Tasks already running in this repo whose areas this one touches (CARD-0063 S3). The
    /// ergonomic centre of the card: the caller declares intent and is told, at once, what that
    /// intent costs — a wait, or a rebase to expect. Empty when nothing overlaps.
    /// </summary>
    IReadOnlyList<ScopeOverlapDto>? ScopeOverlaps = null,
    /// <summary>The card this task bound to (CARD-0040), or null. Printed at dispatch so a
    /// mis-binding is caught by the caller who can still fix it, not on the board a week later.</summary>
    Guid? CardId = null,
    /// <summary>The bound card's identifier — what <c>scripts/antiphon delegate</c> echoes as "bound to CARD-nnnn".</summary>
    string? CardIdentifier = null,
    /// <summary>
    /// How a requested follow-up was dispatched: either on its still-live agent, or as a fresh
    /// delegate after that agent was unavailable. Null when this was not a follow-up.
    /// </summary>
    string? FollowUpMessage = null,
    /// <summary>CARD-0090. The complexity tier that chose kind/level, when one did.</summary>
    TaskComplexity? Complexity = null,
    /// <summary>CARD-0090. The walk that produced kind/level (or exhausted the chain).</summary>
    ComplexityRoutingDto? Routing = null,
    /// <summary>
    /// CARD-0352 S3. True when create stored the Goal-first-line fallback and handed the
    /// task to antiphon-diagnose to replace the title. <c>scripts/antiphon delegate</c> prints
    /// <c>title: pending</c>. Creation never waits on the seat.
    /// </summary>
    bool TitleDiagnosisQueued = false,
    RequiredPlatform RequiredPlatform = RequiredPlatform.Any,
    /// <summary>Canonical display id. Null storage is <c>desktop</c>.</summary>
    string? RunnerId = null,
    RequirementSource RequirementSource = RequirementSource.Default,
    string? ObservedPlatform = null,
    Services.CardWorktreeBaseSelection? WorktreeBase = null);

/// <summary>
/// One running task a newly created task overlaps, and what the dispatcher will do about it.
/// </summary>
/// <param name="Policy"><c>serialise</c> (this task will wait) or <c>warn</c> (it will start anyway).</param>
/// <param name="Areas">The area names or path tokens that intersected; null when the overlap is
/// D3's "two shared writers in one checkout", which needs no declared scope.</param>
public sealed record ScopeOverlapDto(
    Guid TaskId,
    string ShortId,
    string Title,
    WorkspaceMode Workspace,
    string? Branch,
    string Policy,
    string? Areas);

public sealed record ReplyToAgentTaskRequest(
    string? Message = null,
    int? Round = null,
    AnswerOrigin? Origin = null,
    bool InterruptCurrentTurn = false,
    Guid? RequestId = null,
    CeilingAction? CeilingAction = null,
    Guid? EpisodeId = null,
    int? ExtendMinutes = null,
    bool OperatorExtend = false,
    string? CeilingReason = null,
    bool Now = false);

/// <summary>Optional narrow test filter for an explicit <c>POST /land</c> verification.</summary>
public sealed record CommitAgentTaskRequest(IReadOnlyList<string>? Paths, string Message);

public sealed record CommitAgentTaskResponse(string Sha, IReadOnlyList<string> Files);

public sealed record LandAgentTaskRequest(
    string? Verify = null,
    string? ExpectedSourceSha = null,
    Guid? ReviewEvidenceId = null,
    Guid? AdoptFromTaskId = null,
    bool RecoverReviewedSource = false,
    bool IgnoreKnownBrokenTarget = false);

public sealed record ReviewEvidenceDto(
    Guid Id,
    Guid SubjectTaskId,
    string ReviewedSourceSha,
    string? ReviewedSourceRef,
    string? ReviewedRepositoryPath,
    StageOutcomeKind Outcome,
    bool? ReviewedSourceClean = null);

/// <summary>
/// Manual tier bump. Null takes the next rung up (or the role policy's target).
/// <c>AcceptUnverifiedRunner</c> is the one of <see cref="RetryAgentTaskRequest"/>.
/// </summary>
public sealed record EscalateAgentTaskRequest(AgentModelLevel? ModelLevel = null, bool AcceptUnverifiedRunner = false);

/// <summary>
/// CARD-0547 D-4. Optional retry body. <c>AbandonCommitRecovery</c> discards an unresolved
/// commit-recovery obligation (recorded by name); without it such a retry is 409 <c>commit_recovery_pending</c>.
/// CARD-2798: <c>AcceptUnverifiedRunner</c> accepts that the old process may still work beside the new one, because its
/// runner cannot be asked. It needs the operator token and never overrides a process that a runner reports alive.
/// </summary>
public sealed record RetryAgentTaskRequest(bool AbandonCommitRecovery = false, bool AcceptUnverifiedRunner = false);

/// <summary>
/// One named area of a repo, as the areas endpoint reports it (CARD-0063 S2).
/// </summary>
/// <param name="Name">The name a task's <c>scope</c> may use.</param>
/// <param name="Paths">The path globs it owns, as written in the file.</param>
/// <param name="Weight"><c>serialise</c> (the default) or <c>allow</c>.</param>
public sealed record AreaDto(string Name, IReadOnlyList<string> Paths, string Weight);

/// <summary>
/// A repo's declared areas. An empty list is the honest answer for a repo with no
/// <c>antiphon.areas.json</c> — every scope token is then read as a path or an opaque label.
/// </summary>
public sealed record AreaMapDto(string RepoPath, string? SourcePath, IReadOnlyList<AreaDto> Areas);
