using Antiphon.Server.Domain.Enums;

namespace Antiphon.Server.Domain.Entities;

/// <summary>
/// One delegated unit of work. Deliberately NOT a <see cref="Card"/>: cards carry board columns,
/// tracker sync, workflow definitions and a 1:1 worktree, which is far too much for "run the test
/// suite". Tasks are cheap, nest, and can be created in bulk. A task MAY reference a card, but
/// doesn't need one.
///
/// Two shapes only (<see cref="Kind"/>): a Worker does a piece of work and reports; an Orchestrator
/// owns a chunk and runs its own agents. Nothing decomposes work automatically.
///
/// CARD-2896: retention deletes old finished task trees. A new field naming a task, or a new query that depends on an old task
/// merely existing, must be added to TaskReferenceInventory (Infrastructure); only the field case has a guard test.
/// </summary>
public class AgentTask
{
    /// <summary>The server-owned reviewer attempt that received this task's context.</summary>
    public Guid? ReviewerRunId { get; set; }
    public Guid? ReviewerNodeId { get; set; }
    public int? ReviewerAttempt { get; set; }

    /// <summary>Internal no-tool Check transport capability. Never accepted from the public task API.</summary>
    public string? SpecialistInputPolicyJson { get; set; }
    /// <summary>Original optional-work deadline. Null preserves historical dispatch behavior.</summary>
    public DateTime? ExecutionDeadlineAt { get; set; }
    /// <summary>Internal specialist execution snapshot. Null preserves legacy/public pin behavior.</summary>
    public string? SpecialistModelAlias { get; set; }
    public string? SpecialistModelId { get; set; }
    public string? SpecialistEffectiveModelId { get; set; }
    public Guid? SpecialistSessionId { get; set; }
    public DateTime? SpecialistSessionStartedAt { get; set; }
    public Guid? SpecialistProfileRevisionId { get; set; }
    public Guid Id { get; set; }
    /// <summary>Internal outbound preparation purpose; never accepted from the public task API.</summary>
    public Guid? OutboundDeliveryId { get; set; }

    /// <summary>Equals <see cref="Id"/> for roots. Denormalised so a whole run is one query.</summary>
    public Guid RootTaskId { get; set; }

    public Guid? ParentTaskId { get; set; }

    /// <summary>
    /// The prior task this one followed up (CARD-0272). Null when this is not a follow-up.
    /// Set at create from <c>FollowUpOnTask</c> (S2); the column ships with the StageOutcomes table.
    /// </summary>
    public Guid? FollowUpOfTaskId { get; set; }

    /// <summary>
    /// Dispatch-time declaration of which pipeline question this task answers (CARD-0272).
    /// Null = not a stage run (Code/Plan, and any role without an explicit <c>-Stage</c>).
    /// </summary>
    public OrchestrationStage? Stage { get; set; }

    /// <summary>The session the report is delivered into when <see cref="ReplyTo"/> is Session.</summary>
    public Guid? ParentSessionId { get; set; }

    /// <summary>0 for a root. Guards runaway nesting alongside the per-root cost ceiling.</summary>
    public int Depth { get; set; }

    /// <summary>One line — the board chip.</summary>
    public string Title { get; set; } = string.Empty;

    /// <summary>The caller's goal, verbatim. The reporting contract is composed around it at dispatch.</summary>
    public string Goal { get; set; } = string.Empty;

    public AgentTaskKind Kind { get; set; } = AgentTaskKind.Worker;
    public AgentTaskRole Role { get; set; } = AgentTaskRole.Custom;

    /// <summary>
    /// The project on whose behalf this task runs — the scope its <c>{{key:NAME}}</c>
    /// placeholders resolve against. Set once at creation from caller provenance (the parent task,
    /// or the calling session's card/board binding), never from a filesystem path: sibling
    /// worktrees make path matching unsafe. Null means no trustworthy project identity and thus
    /// global-only key resolution (CARD-0115 S1).
    /// </summary>
    public Guid? ProjectId { get; set; }

    /// <summary>
    /// Launch-time env overlay for this task (CARD-0106). JSON object, default <c>{}</c>.
    /// Re-applied on dispatch and on a task-session relaunch; a non-empty overlay excludes
    /// the task from warm-pool reuse because reuse launches no process.
    /// </summary>
    public string LaunchEnvOverrideJson { get; set; } = "{}";

    /// <summary>
    /// Caller-sourced LLM-routing env snapshot, taken at create (CARD-0260 S1). JSON object,
    /// default <c>{}</c>. Filtered to <c>Delegation:LlmEnvInheritance:Names</c>. Merged after
    /// the project default and before this task's agent env, so an explicit override and the
    /// child agent's own <c>LaunchEnvJson</c> still win. Follow-ups and standing-agent pins
    /// leave this empty — those continue an existing process.
    /// </summary>
    public string InheritedLaunchEnvJson { get; set; } = "{}";

    /// <summary>
    /// WHICH AGENT PROGRAM runs this task — a different axis from <see cref="Kind"/> (which is
    /// worker-vs-orchestrator). Defaults to <see cref="AgentKind.ClaudeCode"/>, which is what every
    /// row created before CARD-0084 carries, so nothing about an existing task changes.
    ///
    /// <para>Only <c>ClaudeCode</c> and <c>Grok</c> are delegatable today (CARD-0084 S2's
    /// allowlist), and only a Worker may be Grok: an orchestrator's contract — the deny hook,
    /// delegate command usage, the check interpreter — has only ever been exercised on Claude.</para>
    /// </summary>
    public AgentKind AgentKind { get; set; } = AgentKind.ClaudeCode;

    /// <summary>Resolved from the role policy at creation; an explicit override is recorded in the events.</summary>
    public AgentModelLevel ModelLevel { get; set; } = AgentModelLevel.High;

    /// <summary>
    /// Non-null = this task's kind/level was chosen by a complexity chain and may be re-chosen
    /// by it (dispatch re-walk, Blocked-for-routing resume). Null after an explicit
    /// <c>POST …/reroute</c> — that pick ends chain governance (CARD-0090).
    /// </summary>
    public TaskComplexity? Complexity { get; set; }

    /// <summary>
    /// The pin whose list chose this task's kind/level (CARD-0322). Null on a not-walked create
    /// (0 or 1 candidate after explicit narrowing). No FK: governance is re-resolved by grain,
    /// and an explicit <c>POST …/reroute</c> nulls this the same way it clears
    /// <see cref="Complexity"/>.
    /// </summary>
    public Guid? RoutingPinId { get; set; }

    /// <summary>
    /// The caller's explicit <c>-Kind</c> at create, before pin overlay (CARD-0322 D4/D8). Null
    /// when the field was left open. Re-walks compose only candidates compatible with this ask
    /// so an original <c>-Kind ClaudeCode</c> never expands back to Grok. Cleared by
    /// <c>POST …/reroute</c> with <see cref="RoutingPinId"/>.
    /// </summary>
    public AgentKind? ExplicitAgentKind { get; set; }

    /// <summary>
    /// The caller's explicit <c>-Level</c> at create, before pin overlay. See
    /// <see cref="ExplicitAgentKind"/>.
    /// </summary>
    public AgentModelLevel? ExplicitModelLevel { get; set; }

    /// <summary>
    /// Caller-selected delegatable alias, for example <c>gpt-6.2-astra</c>. Null keeps the tier
    /// ladder. Distinct from <see cref="SpecialistModelAlias"/>, which is an internal snapshot.
    /// </summary>
    public string? RequestedModelAlias { get; set; }

    /// <summary>Set when the task was escalated up a tier — the chip shows the ladder.</summary>
    public AgentModelLevel? EscalatedFrom { get; set; }

    public int Attempt { get; set; } = 1;
    public int MaxAttempts { get; set; } = 2;

    // CARD-1610. A ceiling decision is attempt-scoped and never changes task status.
    // Nullable coordinates preserve historical rows; an acknowledged episode remains audit.
    public Guid? CeilingHoldEpisodeId { get; set; }
    public DateTime? CeilingHeldAt { get; set; }
    public int? CeilingHoldAttempt { get; set; }
    public Guid? CeilingHoldSessionId { get; set; }
    public DateTime? CeilingHoldSessionStartedAt { get; set; }
    public DateTime? CeilingHoldDispatchedAt { get; set; }
    public DateTime? CeilingAcknowledgedAt { get; set; }
    public int? ResolvedCeilingMinutes { get; set; }
    public string? ResolvedCeilingSource { get; set; }
    public double? NextCeilingMinutes { get; set; }
    public int? RequestedCeilingMinutes { get; set; }
    public string? RequestedCeilingReason { get; set; }
    public bool CeilingOperatorExtended { get; set; }

    /// <summary>
    /// Stored initializer stays Shared so existing rows and fixtures keep their mode.
    /// A fresh omitted create is Worktree at admission (CARD-0644); this default is not that decision.
    /// </summary>
    public WorkspaceMode Workspace { get; set; } = WorkspaceMode.Shared;

    /// <summary>Why the create-time workspace was chosen. Null on historical rows.</summary>
    public WorkspaceSource? WorkspaceSource { get; set; }

    /// <summary>
    /// Arm the PreToolUse deny hook in this orchestrator's worktree at dispatch. Null follows
    /// <c>Delegation:OrchestratorDenyHookEnabled</c>; workers never get the hook.
    /// </summary>
    public bool? DenyDirectEdits { get; set; }

    /// <summary>Explicit permission for this task alone to fast-forward master. Null on older tasks.</summary>
    public bool? MayPushMaster { get; set; }

    /// <summary>
    /// Absolute directory the delegate runs in. A property of the TASK, not inherited from the
    /// parent — that is what makes cross-repo orchestration (an agent per repo) work. Validated
    /// against <c>Delegation.AllowedRoots</c> at creation.
    /// </summary>
    public string WorkingDirectory { get; set; } = string.Empty;

    /// <summary>Repo toplevel derived from the working directory; null when it isn't a git repo.</summary>
    public string? RepoPath { get; set; }

    /// <summary>
    /// The card this task's work is against (CARD-0040). The missing edge between delegation and
    /// the board: with it, "work started" and "work settled" are durable rows a sweep can move a
    /// card on, instead of a convention that only ever lived in the title's prose.
    ///
    /// <para>Set once at creation, in precedence order: an explicit <c>Card</c> on the request; the
    /// parent / followed-up / conflicted task's binding; the FIRST <c>CARD-nnnn</c> in the title.
    /// Specialist rows (Check, Distill, Diagnose) are never bound — they are about a task (or a
    /// card they were handed), not work that should move a card.
    /// Null is normal and never an error: the task runs, the card simply does not move.</para>
    ///
    /// <para>The FK is <c>ON DELETE SET NULL</c>. Cards are archived rather than deleted, but a
    /// task must never become undeletable by <c>DataRetentionService</c> because of a card.</para>
    /// </summary>
    public Guid? CardId { get; set; }
    public Guid? CardWorkflowStageId { get; set; }

    public Guid? WorktreeId { get; set; }

    /// <summary>Immutable confirmed publication selected for an isolated verification snapshot.</summary>
    public Guid? SourceLandingOperationId { get; set; }
    public string? SourceLandingSha { get; set; }
    public string? VerificationCreationJson { get; set; }
    public int? VerificationCustodyContractVersion { get; set; }
    public long VerificationExecutionRevision { get; set; }
    public string? VerificationCleanupSealJson { get; set; }
    public string? VerificationCleanupResidue { get; set; }
    public DateTime? VerificationCleanupStartedAt { get; set; }
    public bool VerificationDirectoryRemoved { get; set; }
    public bool VerificationRegistrationRemoved { get; set; }
    public bool VerificationBranchRemoved { get; set; }

    /// <summary>
    /// Where a Worktree task actually runs — filled at dispatch by <c>git worktree add</c>. The
    /// card-scoped <see cref="Worktree"/> entity requires a card, which a task doesn't have, so the
    /// task carries its own worktree coordinates.
    /// </summary>
    public string? WorktreePath { get; set; }

    public DesktopWorkspaceKind DesktopWorkspaceKind { get; set; }
    public Guid? TaskRefWorkspaceBindingId { get; set; }

    /// <summary>The task branch the worktree is on; what merges into <see cref="MergeTargetRef"/>.</summary>
    public string? WorktreeBranch { get; set; }

    /// <summary>
    /// CARD-0604 D-15: the phone-home runner this task runs on, or null for the desktop. It is a
    /// routing field only. <see cref="WorktreePath"/> stays the DESKTOP worktree and stays
    /// canonical, so landing, retirement, residue and the ~190 consumer sites are untouched.
    /// </summary>
    public string? RunnerId { get; set; }

    /// <summary>CARD-0710. Frozen at create. Card edits never move a queued or running task.</summary>
    public RequiredPlatform RequiredPlatform { get; set; } = RequiredPlatform.Any;

    /// <summary>CARD-0710. Why <see cref="RequiredPlatform"/> was chosen.</summary>
    public RequirementSource RequirementSource { get; set; } = RequirementSource.Default;

    /// <summary>
    /// CARD-0710. The runner's reported OS at create. Null when it was not observed.
    /// Never <see cref="RequiredPlatform.Any"/>.
    /// </summary>
    public string? ObservedPlatform { get; set; }

    /// <summary>CARD-0710. Runtime defaults revision that placed a fresh task. Null on older rows.</summary>
    public long? RunnerDefaultsRevision { get; set; }

    /// <summary>CARD-0710. Which rule selected <see cref="RunnerId"/>.</summary>
    public RunnerSelectionSource? RunnerSelectionSource { get; set; }

    /// <summary>CARD-0710. Bounded reason the selected host won, including excluded preferences.</summary>
    public string? PlacementReason { get; set; }

    /// <summary>
    /// The POSIX path of the runner-side MIRROR of <see cref="WorktreePath"/>, created by the
    /// runner from the branch this task pushed to origin. Null for a desktop task. The session's
    /// cwd is this; the desktop worktree is fast-forwarded from the branch at settlement.
    /// </summary>
    public string? RemoteWorktreePath { get; set; }

    /// <summary>
    /// CARD-0633 D-6/D-7: consecutive failed remote preparations (branch push + runner mirror) for
    /// this task. Reset to zero when a mirror is recorded.
    /// </summary>
    public int RemotePrepFailures { get; set; }

    /// <summary>
    /// CARD-0633 D-6/D-7: the dispatcher holds this Queued task until this instant. Written by the
    /// remote preparer's backoff; generic so a later hold class can reuse it. Null means no hold.
    /// </summary>
    public DateTime? DispatchNotBeforeAt { get; set; }

    /// <summary>
    /// Set when retirement could not remove <see cref="RemoteWorktreePath"/> on the runner. A
    /// mirror is never deleted on a guess: the residue is recorded for the operator's sweep.
    /// </summary>
    public string? RemoteWorktreeResidue { get; set; }

    /// <summary>
    /// CARD-0824 S1. The runner workspace slot (<c>ws-NN</c>) and lease generation this task leased.
    /// Kept as history after the release clears <see cref="RemoteWorktreePath"/>; ownership compares
    /// the pair, never the reused path.
    /// </summary>
    public string? RemoteWorkspaceSlotId { get; set; }

    public int? RemoteWorkspaceSlotGeneration { get; set; }

    /// <summary>CARD-0824 S1. When the server reconciler's release of the slot succeeded. Null while owed.</summary>
    public DateTime? RemoteWorkspaceSlotReleasedAt { get; set; }

    /// <summary>CARD-0824 S1 §3.12 (<c>scripts/antiphon delegate create --cold-workspace</c>). The slot lease also wipes native build output.</summary>
    public bool WorkspaceColdReset { get; set; }

    /// <summary>CARD-2140 S3b-3 (<c>scripts/antiphon delegate create --own-worktree</c>). The task keeps its own checkout, never a desktop slot.</summary>
    public bool OwnWorktree { get; set; }

    /// <summary>Branch a Worktree task merges into. Defaults to the parent's branch; null leaves it for a human.</summary>
    public string? MergeTargetRef { get; set; }

    /// <summary>
    /// CARD-0508. The base the caller asked for. Written at create, never by the server.
    /// CARD-0613 filled the missing path: <c>delegate --start-ref</c> ->
    /// <c>CreateAgentTaskRequest.WorktreeBaseRequestedRef</c> -> here, validated at create and
    /// resolved once at provisioning. Null means the ordinary MergeTarget/default precedence.
    /// </summary>
    public string? WorktreeBaseRequestedRef { get; set; }

    /// <summary>
    /// CARD-0508. The base actually used to cut the worktree. Written once at provisioning, then
    /// immutable. Distinct from <see cref="WorktreeBaseRequestedRef"/> so a reuse cannot relabel
    /// a recorded DefaultBranch decision as Explicit.
    /// </summary>
    public string? WorktreeBaseRef { get; set; }

    /// <summary>CARD-0508. Why <see cref="WorktreeBaseRef"/> was chosen. Unset on historical rows.</summary>
    public WorktreeBaseSource WorktreeBaseSource { get; set; }

    /// <summary>
    /// CARD-0508. The sibling (CardCurrent) or repair owner (Repair) whose branch/SHA was chosen.
    /// No FK — retained if that row is later removed.
    /// </summary>
    public Guid? WorktreeBaseTaskId { get; set; }

    /// <summary>Requested selection remains fixed through queueing and retry.</summary>
    public RequestedWorktreeBaseMode RequestedWorktreeBaseMode { get; set; }
    public Guid? RequestedWorktreeBaseTaskId { get; set; }
    /// <summary>The source branch label at actual creation; the SHA remains WorktreeBaseSha.</summary>
    public string? WorktreeBaseBranch { get; set; }
    /// <summary>Bounded create-time advisory, retained to explain launch-time changes.</summary>
    public string? WorktreeBasePreviewJson { get; set; }

    /// <summary>Advisory file lease — two Shared tasks with intersecting globs are serialised.</summary>
    public string? Scope { get; set; }

    /// <summary>
    /// What the task actually touched, mapped back onto the repo's areas at settlement
    /// (CARD-0063 S4). Same shape as <see cref="Scope"/>: area names, plus any path that matched
    /// no area. Observability only — nothing is ever failed, held or killed for drifting.
    /// </summary>
    public string? ObservedScope { get; set; }

    /// <summary>Pinned agent; null means an ephemeral one is spawned at the task's tier.</summary>
    public Guid? AgentId { get; set; }

    /// <summary>
    /// The delegate's name, snapshotted at dispatch. Denormalised on purpose: an ephemeral agent's
    /// row is deleted when the task settles, and the board chip must keep naming who ran the work.
    /// </summary>
    public string? AgentName { get; set; }

    public Guid? AgentSessionId { get; set; }

    /// <summary>CARD-0412: live retained capacity-wait episode, if this task is waiting for capacity.</summary>
    public Guid? CapacityWaitId { get; set; }

    /// <summary>Typed wait reason while Status remains Working during a capacity wait.</summary>
    public string? CapacityWaitReason { get; set; }

    /// <summary>
    /// True while this Working task is the current quiescent retained CapacityWait (excluded from
    /// MaxConcurrentTasks). Historical CapacityWaitId alone is not this flag.
    /// </summary>
    public bool CapacityWaitRetained { get; set; }

    /// <summary>Throwaway agent — hidden from the agents page and removed when the task settles.</summary>
    public bool Ephemeral { get; set; } = true;

    public AgentTaskStatus Status { get; set; } = AgentTaskStatus.Queued;
    public AgentTaskReplyTo ReplyTo { get; set; } = AgentTaskReplyTo.None;

    /// <summary>
    /// The delegate's final assistant message, UNTOUCHED. Forwarding may excerpt it (§2.4 of the
    /// spec) but this always holds the original.
    /// </summary>
    public string? Result { get; set; }

    /// <summary>
    /// CARD-0330: what the output distiller produced for this report, when one ran. The raw
    /// <see cref="Result"/> is never modified.
    /// </summary>
    public string? DistilledResult { get; set; }

    /// <summary>
    /// Absolute full-report pointer: preferably the verified exact UTF-8 canonical copy retained
    /// outside the delegate worktree. Legacy transport spills may point at delegate-authored
    /// detail instead; Apply must verify exact Result content before advertising that file.
    /// Null means recovery through Result/the task API. No historical rows are backfilled.
    /// </summary>
    public string? ResultFilePath { get; set; }

    /// <summary>The first repository markdown deliverable named by the immutable final report.</summary>
    public string? DeliverablePath { get; set; }

    /// <summary>The branch holding <see cref="DeliverablePath"/> when it was not on disk at settlement.</summary>
    public string? DeliverableRef { get; set; }

    /// <summary>
    /// CARD-0146: parsed from the report's <c>--- next stage ---</c> block at settlement.
    /// Null when the block was missing or the token was unrecognised. Never a settlement gate.
    /// Distinct from <see cref="Stage"/> (the CARD-0272 landing-step axis).
    /// </summary>
    public PipelineHandoffKind? NextStage { get; set; }

    /// <summary>
    /// The <c>handoff:</c> line from the same block, clipped at 400 characters. Null when absent.
    /// </summary>
    public string? NextHandoff { get; set; }

    /// <summary>
    /// CARD-0337: directory of the settlement document bundle (PDF + sources) under
    /// <c>.antiphon/deliverables/</c>. Null when the task produced no documents.
    /// </summary>
    public string? DeliverableBundleDir { get; set; }

    /// <summary>Absolute path of the rendered PDF inside <see cref="DeliverableBundleDir"/>, if render succeeded.</summary>
    public string? DeliverablePdfPath { get; set; }

    /// <summary>How many source documents the bundle holds.</summary>
    public int DeliverableFileCount { get; set; }

    /// <summary>Why the PDF is missing, capped at 300 characters. Sources may still be present.</summary>
    public string? DeliverableRenderError { get; set; }

    /// <summary>When S3 attached at least one bundle file to a channel turn. Null until then.</summary>
    public DateTime? DeliverableDeliveredAt { get; set; }

    /// <summary>When an operator first opened this task's deliverable or report.</summary>
    public DateTime? ReadAt { get; set; }

    public string? FailureReason { get; set; }

    /// <summary>
    /// Machine-readable class of <see cref="FailureReason"/> when one was assigned (CARD-0256).
    /// Null on every legacy failure and on failures that still only have prose. The create/retry
    /// repeat guard keys on this, never on parsing <see cref="FailureReason"/>.
    /// </summary>
    public AgentTaskFailureCode? FailureCode { get; set; }

    /// <summary>Settlement and recipient for a full submitted completion or authenticated parent read.</summary>
    public DateTime? ReceivedReportCompletedAt { get; set; }
    public Guid? ReceivedReportSessionId { get; set; }
    public long? ReceivedReportPromptSequence { get; set; }

    /// <summary>The normalized digest of the settled report last read by this task's parent session.</summary>
    public string? LastPolledResultHash { get; set; }

    /// <summary>When the parent session last read <see cref="LastPolledResultHash"/> through status polling.</summary>
    public DateTime? LastPolledResultAt { get; set; }

    /// <summary>
    /// When a caller completion note for this task was persisted on the session queue.
    /// Survives <c>PruneQueuedMessagesAsync</c>: sourced tasks are exempt from task pruning, but
    /// Sent queue rows are not, and recovery must not treat a pruned Sent row as never delivered.
    /// </summary>
    public DateTime? CompletionNoteQueuedAt { get; set; }

    /// <summary>Digest of the report last stamped into a caller completion note for this task.</summary>
    public string? CompletionNoteDigest { get; set; }

    /// <summary>Guards against two dispatcher ticks claiming the same task.</summary>
    public Guid ConcurrencyToken { get; set; } = Guid.NewGuid();

    /// <summary>Hashed bearer the delegate's session presents when calling back. Never stored raw.</summary>
    public string? TokenHash { get; set; }

    public DateTime CreatedAt { get; set; }
    public DateTime? DispatchedAt { get; set; }
    public DateTime? CompletedAt { get; set; }

    /// <summary>
    /// GitHub #235: the person who requested the task (a code-host login): the signed-in person for a task created over
    /// the API, else the owner of the calling session's task or of its card. Tasks created before #235 have none.
    /// </summary>
    public string? OwnerLogin { get; set; }

    /// <summary>
    /// When an unbound-session recovery settled this task. Unlike <see cref="CompletedAt"/>, this
    /// is not an observed delegate completion, so duration consumers can label or exclude it.
    /// </summary>
    public DateTime? RecoveredAt { get; set; }

    /// <summary>
    /// Roughly how long the caller thinks this will take, in minutes (CARD-0047). Resolved at
    /// creation from the request or <c>Delegation:DefaultExpectedMinutes</c>, so it is always a
    /// number and the scheduler never has to reason about "unset".
    ///
    /// <para>It is a HINT, NEVER A DEADLINE. Nothing fails, escalates, kills or reprioritises a
    /// task because it ran past this — the existing stall and delivery clocks
    /// (<c>AutoEscalateStalledAsync</c>, <c>FailNeverStartedAsync</c>) are independent and are not
    /// fed by it. All it does is decide when the FIRST check-in happens.</para>
    /// </summary>
    public int ExpectedDurationMinutes { get; set; } = 10;

    /// <summary>
    /// When the next scheduled check-in on this delegate is due, or null for "never check".
    /// Armed at dispatch only when <see cref="ReplyTo"/> is Session — a check with nobody to
    /// deliver to is dead weight — and advanced (re-armed BEFORE the check runs, so a crash
    /// mid-check skips one check instead of looping) by the dispatcher's check sweep.
    /// </summary>
    public DateTime? NextCheckAt { get; set; }

    /// <summary>How many check-ins have been claimed for this task; drives the backoff and the cap.</summary>
    public int CheckCount { get; set; }

    /// <summary>Frozen facts for the latest Check, retained across caller enqueue failures.</summary>
    public string? CheckFactsSnapshotJson { get; set; }

    /// <summary>
    /// A land is wanted and has not reached an outcome (CARD-0331). Non-null is the durable
    /// queue; the in-process channel is only a hand-off. Cleared with every terminal land
    /// outcome; kept through <c>Conflicted</c> until the Merge delegate resolves the parent.
    /// </summary>
    public DateTime? LandRequestedAt { get; set; }

    /// <summary>The <c>-Verify</c> filter to use when this request runs. Cleared with <see cref="LandRequestedAt"/>.</summary>
    public string? LandVerifyFilter { get; set; }

    /// <summary>
    /// When the current attempt passed the Shared-writer gate and started git work.
    /// Null while queued or held. Nulled by the sweep when it records an interrupted attempt.
    /// </summary>
    public DateTime? LandStartedAt { get; set; }

    /// <summary>
    /// How many times this request started git work. Reset by <c>RequestAsync</c>; left in
    /// place after the outcome.
    /// </summary>
    public int LandAttempt { get; set; }

    /// <summary>Durable landing evidence; scheduling retries never clear this association.</summary>
    public Guid? ActiveLandingId { get; set; }
    public Guid? CurrentLandRequestId { get; set; }

    /// <summary>
    /// UNCACHED input tokens only. The three input counters are kept apart because they are priced
    /// apart — a cache read is ~0.1x this, a cache write 1.25x (CARD-0023). Anything showing a
    /// human "tokens in" wants the sum of all three, not this alone.
    /// </summary>
    public long TokensIn { get; set; }

    /// <summary>Cached prefix re-read on a turn — the counter that dominates an agentic session.</summary>
    public long CacheReadTokens { get; set; }

    /// <summary>Tokens written into the prompt cache.</summary>
    public long CacheCreationTokens { get; set; }

    public long TokensOut { get; set; }
    public decimal CostUsd { get; set; }

    /// <summary>
    /// Which costing model produced <see cref="CostUsd"/> (<see cref="Services.DelegationCost.PricingVersion"/>).
    /// 0 means the row was priced before CARD-0023 — cache reads billed as fresh input against a
    /// stale rate table, so roughly an order of magnitude high. The per-root ceiling still sums
    /// those rows, so they are labelled in the API and UI rather than silently trusted.
    /// </summary>
    public int CostPricingVersion { get; set; }

    /// <summary>
    /// How the stored report was classified at settlement (CARD-0159). Default
    /// <see cref="AgentTaskReportEvidence.Legacy"/> so every pre-existing row is labelled rather
    /// than guessed; a new settlement always writes a non-Legacy value.
    /// </summary>
    public AgentTaskReportEvidence ReportEvidence { get; set; }

    /// <summary>
    /// When the one "please send the closing report line" nudge was queued (CARD-0159). Null means
    /// not yet asked; a second unmarked <c>end_turn</c> after the delivered nudge settles rather
    /// than nudging again (CARD-0248).
    /// </summary>
    public DateTime? ReportNudgedAt { get; set; }

    /// <summary>
    /// Transcript Sequence of the TurnEnd boundary the one nudge (CARD-0159) was issued against
    /// (CARD-0248). Settle-anyway requires the current boundary to be LATER than this one — the
    /// contract is "asked once and it ended ANOTHER turn unmarked", and before this column the
    /// same boundary re-entering through the 5 s sweep satisfied it.
    /// </summary>
    public long? ReportNudgedSequence { get; set; }

    /// <summary>
    /// The SessionQueuedMessages row carrying the nudge (CARD-0248). Settle-anyway also requires
    /// that row's SentAt to be non-null: a WhenIdle nudge can sit queued for many minutes while
    /// the delegate is genuinely mid-turn, and settling before it is typed answers a question
    /// that was never asked.
    /// </summary>
    public Guid? ReportNudgeMessageId { get; set; }

    /// <summary>
    /// When the caller last answered this task (CARD-0348) — the At of the newest Replied event,
    /// on the row so the elapsed clocks (check header, completion note, status DTO) read it without
    /// a timeline query. Stamped by both reply paths. Null until the first reply; cleared by
    /// RequeueAsync because it describes this attempt only.
    /// </summary>
    public DateTime? RepliedAt { get; set; }

    // CARD-0667: inert until confirmed-seat answer recovery is connected. Ordinary authorized
    // task input, separate from the payload-free release ledger; never clipped to a report excerpt.
    public string? ReleasedSeatAnswer { get; set; }
    public Guid? ReleasedSeatAnswerId { get; set; }
    public Guid? ReleasedSeatAnswerRoundId { get; set; }
    public Guid? ReleasedSeatAnswerReleaseId { get; set; }
    public int? ReleasedSeatAnswerTargetAttempt { get; set; }
    public DateTime? ReleasedSeatAnswerAcceptedAt { get; set; }

    /// <summary>
    /// Transcript high-water mark (max TranscriptEntries.Sequence on the delegate's session) at the
    /// moment a Blocked task was answered (CARD-0348). The answer starts a NEW turn; until it ends
    /// the session's newest TurnEnd is the boundary the block was settled from, and settlement
    /// walking back from it re-Blocked the row on the stale report within one 5 s tick. Settlement
    /// refuses any turn whose PROMPT is at or below this — the prompt, not the boundary, so a
    /// promptless boundary (restart marker) cannot walk back to the old brief either. Stamped only
    /// by the Blocked → Working reply; the in-turn question-tool reply leaves it null because that
    /// turn's prompt is legitimately older than the reply. Cleared by RequeueAsync: sequences are
    /// per session.
    /// </summary>
    public long? RepliedAtSequence { get; set; }

    /// <summary>
    /// HEAD SHA of the task worktree at creation (CARD-0159 S3). The no-merge-target base for
    /// <c>git=N commits, M files</c> on the completion header, and the same base
    /// <c>DelegateCheckProbe</c> uses so the check digest and the header agree. Null on legacy
    /// rows → <c>git=base unknown</c>.
    /// </summary>
    public string? WorktreeBaseSha { get; set; }

    /// <summary>
    /// CARD-0499. The original Code/Worktree landing owner this repair is attributed against.
    /// Historical identity; no FK — retained even if the owner row is later removed.
    /// </summary>
    public Guid? RepairSourceTaskId { get; set; }

    /// <summary>CARD-0499. Versioned <c>ProgressBaselineSnapshot</c> JSON captured with the first dispatch claim.</summary>
    public string? ProgressBaselineJson { get; set; }

    /// <summary>CARD-0499. Versioned <c>CompletionProgressEvidence</c> JSON persisted at settlement.</summary>
    public string? CompletionProgressEvidenceJson { get; set; }

    /// <summary>
    /// CARD-0527. Per-task commit-on-settle policy. Null inherits from the project, then
    /// <c>Delegation:CommitOnSettle</c>. Merge and Commit children are created as Never.
    /// </summary>
    public CommitOnSettlePolicy? CommitOnSettle { get; set; }

    /// <summary>
    /// CARD-0527. Repo HEAD at spawn of a Commit-role child, so its settlement can audit the
    /// commits it produced. Null on every other role.
    /// </summary>
    public string? CommitBaselineSha { get; set; }

    /// <summary>Independent upstream identity, SHA and inspection outcome at Commit-child creation.</summary>
    public string? CommitUpstreamBaselineJson { get; set; }

    /// <summary>
    /// CARD-0299 S2. How many times a cold Codex first-delivery <c>NoSubmitOutput</c> has
    /// already killed-and-relaunched this task. Default 0. Compared to
    /// <c>DelegationSettings.BootWedgeRelaunchLimit</c> (1).
    /// </summary>
    public int BootWedgeRelaunchCount { get; set; }

    /// <summary>
    /// CARD-0294 S1. The caller's own words for what this task is already authorised to do,
    /// trimmed, at most 2 000 characters. Null when none was given at dispatch. Injected into
    /// the child's brief and replayed by <c>POST …/continue</c>.
    /// </summary>
    public string? StandingAuthority { get; set; }

    /// <summary>
    /// CARD-0294 S3 column. Default false. CARD-0369 refuses <c>autoContinue</c> at create, so new
    /// rows stay false. Historical rows may still be true. Nothing continues a task from this flag,
    /// and <see cref="AutoContinuedAt"/> is not set by the server.
    /// </summary>
    public bool AutoContinueOnWait { get; set; }

    /// <summary>
    /// CARD-0294 S3. Reserved for a once-only fire. The server does not set it. A later Block
    /// can still show a historical stamp.
    /// </summary>
    public DateTime? AutoContinuedAt { get; set; }

    /// <summary>
    /// CARD-0407. Canonical validated grant snapshot including server-resolved provenance.
    /// Null when the dispatch has no internal-decision policy. Immutable after create;
    /// same-task retry/escalation keep it, new tasks never inherit it.
    /// </summary>
    public string? InternalDecisionPolicyJson { get; set; }

    /// <summary>SHA-256 hex of <see cref="InternalDecisionPolicyJson"/>. Null iff the JSON is null.</summary>
    public string? InternalDecisionPolicyHash { get; set; }

    /// <summary>
    /// CARD-0544 D-1/S1. 1 for every Code/Review task created after the verification profile
    /// shipped; null on historical rows and other roles. Only a versioned row carries a round.
    /// </summary>
    public int? VerificationProfileVersion { get; set; }

    /// <summary>CARD-0544. Commissioned ordinary-verification round. Final when omitted; immutable after create.</summary>
    public VerificationRound? VerificationRound { get; set; }

    /// <summary>CARD-0544 D-2. The original Code landing owner an Interim round verifies. Null for Final.</summary>
    public Guid? VerificationSubjectTaskId { get; set; }

    /// <summary>
    /// CARD-2526. Declared landing owner a Review's evidence may bind to; validated at create, immutable;
    /// null keeps the self/follow-up/card rule.
    /// </summary>
    public Guid? ReviewSubjectTaskId { get; set; }

    /// <summary>CARD-0544 D-2. The full-scope Review outcome an Interim round is baselined against.</summary>
    public Guid? VerificationBaselineOutcomeId { get; set; }

    /// <summary>
    /// CARD-0544 D-7. Immutable admission snapshot: card policy revision, baseline SHA, selection
    /// reference and readiness identities. Null for Final and for historical rows.
    /// </summary>
    public string? VerificationAdmissionJson { get; set; }

    /// <summary>
    /// CARD-0544 D-5. Set on an original landing owner, atomically with the first admitted Interim
    /// Code or Review for it. Never cleared: land then requires a Clean Final/Full Review.
    /// </summary>
    public bool RequiresFinalVerificationReview { get; set; }

    /// <summary>
    /// CARD-0407. Server-owned Git observation baseline for settlement path audit. Null until
    /// a later slice captures it at dispatch; workers cannot supply or refresh it.
    /// </summary>
    public string? InternalDecisionAuditBaselineJson { get; set; }

    public Card? Card { get; set; }
    public CardWorkflowStage? CardWorkflowStage { get; set; }
    public AgentTask? ParentTask { get; set; }
    public ICollection<AgentTask> Children { get; set; } = new List<AgentTask>();
    public ICollection<AgentTaskEvent> Events { get; set; } = new List<AgentTaskEvent>();
}

/// <summary>
/// Append-only timeline for a task — dispatched, escalated, merged, conflicted, retried. Gives the
/// board drawer its history and mirrors the existing <c>AuditRecord</c> habit.
/// </summary>
public class AgentTaskEvent
{
    // CARD-1514. Nullable snapshots preserve historical rows. The telemetry observer never
    // guesses an old attempt or host from the task's mutable current state.
    public int? LoadAttempt { get; set; }
    public string? LoadRunnerId { get; set; }
    public Guid? LoadSessionId { get; set; }
    public DateTime? LoadQueuedAt { get; set; }
    public DateTime? LoadDispatchedAt { get; set; }
    public AgentTaskStatus? LoadStatus { get; set; }
    /// <summary>True until the host-load observer has consumed this event, so its poll reads only the open ones.</summary>
    public bool LoadObservationPending { get; set; } = true;
    public Guid Id { get; set; }
    public Guid AgentTaskId { get; set; }
    /// <summary>Worker session bound by a Dispatched event; null on older and other events.</summary>
    public Guid? AgentSessionId { get; set; }
    public AgentTaskEventType Type { get; set; }
    public AgentModelLevel? ModelLevel { get; set; }
    public string Detail { get; set; } = string.Empty;
    /// <summary>
    /// Exact marked caller input on Refined/Replied. On the checkout's Created event,
    /// pending warning drafts until the first agent dispatch consumes them.
    /// </summary>
    public string? InputBody { get; set; }
    public DateTime At { get; set; }
    public Guid? LandingOperationId { get; set; }
    public Guid? LandRequestId { get; set; }
    public bool IsLandTerminal { get; set; }
    public LandPublicationOutcome? LandingPublication { get; set; }
    public LandCleanupStatus? LandingCleanup { get; set; }
    public LandOperationMode? LandingMode { get; set; }

    public AgentTask AgentTask { get; set; } = null!;
}
