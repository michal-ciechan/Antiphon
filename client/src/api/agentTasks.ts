import { keepPreviousData, useMutation, useQuery, useQueryClient } from '@tanstack/react-query'
import { apiGet, apiPost } from './client'
import type { AgentModelLevel } from './agents'
import type { AgentKind } from './boards'
import type { SessionRunnerCatalogueEntry } from './sessionRunners'

/**
 * Delegated agent tasks (feature 007). One task is one delegated unit of work — deliberately not a
 * Card: tasks are cheap, they nest, and hundreds can exist for a single run.
 */

/** The only structural choice when delegating: do a piece of work, or own a chunk and run agents. */
export type AgentTaskKind = 'Worker' | 'Orchestrator'

export type AgentTaskRole =
  | 'Custom'
  | 'Plan'
  | 'Code'
  | 'Review'
  | 'Debug'
  | 'Coverage'
  | 'Docs'
  | 'Commit'
  | 'Test'
  | 'Deploy'
  | 'Merge'
  /**
   * Interpret one check-in bundle (CARD-0047). Machinery, not delegated work: the check worker
   * creates these pinned to the standing check interpreter, and the list endpoint hides them
   * unless `includeChecks` is asked for. Deliberately absent from AGENT_TASK_ROLES — it is not a
   * role a human picks.
   */
  | 'Check'
  /**
   * Distill a settled report (CARD-0330). Reserved specialist role; hidden unless
   * `includeChecks` is asked for. Absent from AGENT_TASK_ROLES.
   */
  | 'Distill'
  /**
   * Title an untitled task or label an unlabelled card (CARD-0352). Machinery, hidden unless
   * `includeChecks` is asked for. Absent from AGENT_TASK_ROLES.
   */
  | 'Diagnose'
  /** Diagnose a card's root cause (CARD-0146). A pipeline stage. */
  | 'Investigate'
  /** Write the verification design for a plan (CARD-0146). A pipeline stage at Plan tier. */
  | 'TestDesign'
  | 'Mutation'

export type AgentTaskStatus =
  | 'Queued'
  | 'Dispatched'
  | 'Working'
  /** The delegate asked a question — it needs an answer, not a retry. */
  | 'Blocked'
  | 'Succeeded'
  | 'Failed'
  | 'Canceled'

/** How a settled report was classified (CARD-0159). Legacy on every pre-existing row. */
export type AgentTaskReportEvidence =
  | 'Legacy'
  | 'Marked'
  | 'UnmarkedAfterNudge'
  | 'QuestionHeuristic'
  | 'FinalMessageMissing'
  | 'Exempt'
  | 'UnmarkedWaiting'

export type WorkspaceMode = 'Shared' | 'Worktree' | 'ReadOnly'

export type AgentTaskEventType =
  | 'Created'
  | 'Dispatched'
  | 'Escalated'
  | 'Blocked'
  | 'Replied'
  | 'Merged'
  | 'Conflicted'
  | 'Retried'
  | 'Completed'
  | 'Failed'
  | 'Canceled'
  | 'Rejected'
  /** Something legal but risky — an orchestrator sharing its caller's directory. */
  | 'Warning'
  /** A scheduled check-in ran (CARD-0047) — an observation, never a state change. */
  | 'Check'
  /** The caller refined the task mid-flight (CARD-0062) — what the delegate was told and when. */
  | 'Refined'
  | 'ApiErrorDeferred'
  | 'NoteShrunk'
  | 'HumanNotified'
  | 'Held'
  | 'ScopeDrift'
  | 'LandRequested'
  | 'Landed'
  | 'LandRefused'
  | 'Rerouted'
  | 'LandedWithResidue'
  | 'AlreadyPresent'
  | 'LandingCleanup'
  /** A settled report was distilled (CARD-0330). Reserved so CARD-0352 can land the substrate. */
  | 'Distilled'
  /** The diagnose seat applied a title or labels (CARD-0352). */
  | 'Diagnosed'
  /** An orchestrator recorded a finding override for a stage run (CARD-0272 S3). */
  | 'FindingRecorded'
  /** CARD-0535: a queued dispatcher hold aged past the warning or error threshold. */
  | 'HeldAged'

export interface AgentTaskSummaryDto {
  id: string
  rootTaskId: string
  parentTaskId: string | null
  depth: number
  title: string
  kind: AgentTaskKind
  role: AgentTaskRole
  /** WHICH AGENT PROGRAM ran (or will run) it — ClaudeCode unless the caller chose Grok. */
  agentKind: AgentKind
  modelLevel: AgentModelLevel
  /** Set when the task was bumped up a tier — the chip shows the ladder, not just the destination. */
  escalatedFrom: AgentModelLevel | null
  status: AgentTaskStatus
  workspace: WorkspaceMode
  workingDirectory: string
  repoPath: string | null
  /** Where a Worktree task actually runs — the throwaway checkout, branch included. */
  worktreePath: string | null
  worktreeBranch: string | null
  scope: string | null
  /** Areas the task actually touched, filled at settlement (CARD-0063 S4). */
  observedScope?: string | null
  agentId: string | null
  agentName: string | null
  agentSessionId: string | null
  attempt: number
  createdAt: string
  dispatchedAt: string | null
  completedAt: string | null
  readAt?: string | null
  deliverablePath?: string | null
  deliverableRef?: string | null
  /** Non-null when recovery settled an unbound session without observing completion. */
  recoveredAt: string | null
  /** UNCACHED input only — add the two cache counters for a human "tokens in". */
  tokensIn: number
  /** Cached prefix re-read per turn, priced at ~0.1x input. Dominates an agentic session. */
  cacheReadTokens: number
  cacheCreationTokens: number
  tokensOut: number
  costUsd: number
  /**
   * 0 means the figure predates the CARD-0023 pricing fix (cache reads billed as fresh input, stale
   * rates) and is roughly 10x high — shown as a legacy estimate rather than passed off as current.
   */
  costPricingVersion: number
  /** This task plus everything under it — what a collapsed sub-orchestrator row reports. */
  subtreeCostUsd: number
  childCount: number
  /**
   * The caller's declared duration hint, in minutes (CARD-0047). NEVER a deadline — a task past it
   * is not late, it has only reached the point where the first check-in was scheduled.
   */
  expectedDurationMinutes: number
  /** When the next scheduled check-in is due; null means this task is never checked. */
  nextCheckAt: string | null
  checkCount: number
  /** A land is wanted and has not reached an outcome (CARD-0331). */
  landRequestedAt?: string | null
  /** When the current land attempt started git work. Null while queued or held. */
  landStartedAt?: string | null
  /** How many times this land request started git work. */
  landAttempt?: number
  /** The card this task's work is against (CARD-0040); null when nothing bound. */
  cardId?: string | null
  /** The bound card's identifier, denormalised at read time. */
  cardIdentifier?: string | null
  /** How the stored report was classified at settlement (CARD-0159). */
  reportEvidence?: AgentTaskReportEvidence
  /** CARD-0090. Set when kind/level was chosen by a complexity chain. */
  complexity?: 'Hard' | 'Medium' | 'Easy' | null
  /** When the caller last answered this task (CARD-0348). Null until the first reply. */
  repliedAt?: string | null
  /** CARD-0515. Stored project, else the bound card's board project. */
  projectId?: string | null
  projectName?: string | null
  /** CARD-0515. Bound card's board only. */
  boardId?: string | null
  boardName?: string | null
  /** CARD-0515. Task, Card, or None (unscoped). */
  scopeSource?: AgentTaskScopeSource
  /** CARD-0710. Frozen requirement. Omitted on an older server. */
  requiredPlatform?: 'Any' | 'Windows' | 'Linux'
  /** Canonical runner. Null or desktop is the desktop. */
  runnerId?: string | null
  requirementSource?: 'Default' | 'Card' | 'Request' | 'FollowUp'
  observedPlatform?: string | null
  runnerDefaultsRevision?: number | null
  runnerSelectionSource?: 'Explicit' | 'ExistingProcess' | 'KindDefault' | 'GlobalDefault' | 'Fallback' | null
  /**
   * CARD-1009. The linked session's persisted effective model. Absent on an older server,
   * and null when no session model was recorded. The chip prefers it over the current tier
   * alias only when the two differ.
   */
  effectiveModelId?: string | null
  /** Explicit delegatable alias stored on the task. Absent on an older server. */
  requestedModelAlias?: string | null
  /** GitHub #235: the person who requested the task (code-host login). */
  ownerLogin?: string | null
}

export type AgentTaskScopeSource = 'Task' | 'Card' | 'None'
export type AgentTaskUnscopedMode = 'exclude' | 'include' | 'only'

export interface AgentTaskScopeOptions {
  projectId?: string | null
  boardId?: string | null
  unscoped?: AgentTaskUnscopedMode
}

export interface AgentTaskScopeDto {
  projectId: string | null
  projectName: string | null
  boardId: string | null
  boardName: string | null
  unscoped: AgentTaskUnscopedMode
}

export interface AgentTaskExcludedByProjectDto {
  projectId: string
  projectName: string | null
  count: number
}

export interface AgentTaskListExcludedDto {
  total: number
  unscoped: number
  byProject: AgentTaskExcludedByProjectDto[]
}

export interface AgentTaskListEnvelopeDto {
  scope: AgentTaskScopeDto | null
  items: AgentTaskSummaryDto[]
  excluded: AgentTaskListExcludedDto
}

export interface AgentTaskEventDto {
  type: AgentTaskEventType
  modelLevel: AgentModelLevel | null
  detail: string
  at: string
  landingOperationId?: string | null
  landingPublication?: 'Unconfirmed' | 'Landed' | 'AlreadyPresent' | 'Refused' | null
  landingCleanup?: 'NotStarted' | 'Pending' | 'Complete' | 'Refused' | null
  landingMode?: 'Fresh' | 'ResumePublication' | 'CleanupRetry' | null
}

export type BlockedKind = 'Question' | 'MergeConflict' | 'CostCeiling' | 'RoutingExhausted'
  | 'SubscriptionQuota' | 'RunnerSync' | 'ReportCompleted'

export type AnswerOrigin = 'Web' | 'Cli' | 'Channel' | 'Authority'

export interface BlockedRoundDto {
  round: number
  question: string
  askedAt: string
  answer: string | null
  answeredAt: string | null
  answeredVia: AnswerOrigin | null
}

export interface BlockedProgressDto {
  branch: string | null
  commits: string[]
  changedFiles: number | null
  untrackedFiles: number | null
  lastCheckDigest: string | null
  lastCheckAt: string | null
  unavailable: string | null
}

export interface BlockedContextDto {
  kind: BlockedKind
  round: number
  blockedAt: string
  question: string
  context: string | null
  priorRounds: BlockedRoundDto[]
  progress: BlockedProgressDto | null
  canAnswer: boolean
  cannotAnswerReason: string | null
  mergeTaskId: string | null
  /** CARD-0294 S2. Vocabulary word: marked-blocked / question-line / waiting-unmarked. */
  reason?: string | null
  /** CARD-0294 S1. Standing authority given at dispatch. */
  authority?: string | null
  /** CARD-0294 S1. True when -Continue can replay the authority. */
  canContinue?: boolean
  /** CARD-0294 S3. When auto-continue already fired. */
  autoContinuedAt?: string | null
}

export interface VerificationExecutionDetailDto {
  executionId: string
  sessionId: string
  acceptedStartedAt: string
  runnerCallIntentAt?: string | null
  custodyReason?: string | null
  receiptDigest?: string | null
  receiptImportedAt?: string | null
  runnerStoreId?: string | null
  hasReceipt: boolean
}

export interface AgentTaskSessionDto {
  sessionId: string
  status: string
  working: boolean
  lastSeenAt: string
  endedAt: string | null
  lastTranscriptAt: string | null
}

export interface AgentTaskDetailDto {
  session?: AgentTaskSessionDto | null
  sourceLandingOperationId?: string | null
  sourceLandingSha?: string | null
  verificationCleanupResidue?: string | null
  verificationCleanupSealId?: string | null
  verificationExecutionRevision?: number
  verificationDirectoryRemoved?: boolean
  verificationRegistrationRemoved?: boolean
  verificationBranchRemoved?: boolean
  verificationExecutions?: VerificationExecutionDetailDto[] | null
  legacyLandReceipt?: { eventId: string; at: string; state: 'LegacyUnverified' | 'NotRequired' | 'Confirmed' } | null
  landRequest?: {
    id: string
    state: string
    requestedAt: string
    startedAt: string | null
    lastEvaluatedAt: string
    lastProgressAt: string
    ageSeconds: number
    noProgressSeconds: number
    attempt: number
    holdReasonCode: string | null
    holdDetail: string | null
    holdingTaskId: string | null
    holdingTaskStatus: string | null
    heldSince: string | null
    holdEpisode: number
    reconciliationError: string | null
    expectedSourceSha?: string | null
    reviewEvidenceId?: string | null
    localBeforeSha?: string | null
    remoteSourceSha?: string | null
    candidateSourceSha?: string | null
    resolvedSourceSha?: string | null
    sourceRefusalReason?: string | null
    schemaVersion?: number
    terminalFailureCode?: string | null
    failureDiagnosticId?: string | null
    failureExceptionType?: string | null
    sourceDiagnosticCommand?: string | null
    sourceDiagnosticExitCode?: number | null
    sourceDiagnosticCode?: string | null
    sourceDiagnosticExceptionType?: string | null
    verificationWait?: {
      kind: 'WaitingForMemory' | 'MemoryFloorFallback'
      availableMb: number
      floorMb: number
      waitedSeconds: number
      maxCpuCount: number
      observedAt: string
      description: string
    } | null
    notifications: Array<{
      id: string; kind: string; state: string; destinationSessionId: string | null
      queueMessageId: string | null; lastErrorCode: string | null; confirmedAt: string | null
      confirmingPromptSequence: number | null
      /** CARD-2955: the session that read the note from its inbox and acknowledged it. */
      collectedBySessionId?: string | null
    }>
  } | null
  landing?: {
    operationId: string
    phase: string
    mode: 'Fresh' | 'ResumePublication' | 'CleanupRetry'
    publication: 'Unconfirmed' | 'Landed' | 'AlreadyPresent' | 'Refused'
    cleanup: 'NotStarted' | 'Pending' | 'Complete' | 'Refused'
    sourceSha: string
    reviewedSha?: string | null
    preparationInputSha?: string | null
    sourceRemoteSha?: string | null
    verifiedSha: string | null
    remoteSha: string | null
    remoteConfirmedAt: string | null
    destinationRef: string
    reason: string | null
  } | null
  summary: AgentTaskSummaryDto
  goal: string
  /** The delegate's final message, untouched — forwarding may excerpt it, this never does. */
  result: string | null
  resultFilePath: string | null
  deliverablePath?: string | null
  deliverableRef?: string | null
  failureReason: string | null
  mergeTargetRef: string | null
  mayPushMaster?: boolean
  requestedWorktreeBaseMode?: 'Auto' | 'Target' | 'Task'
  requestedWorktreeBaseTaskId?: string | null
  worktreeBaseTaskId?: string | null
  worktreeBaseBranch?: string | null
  worktreeBaseSha?: string | null
  worktreeBasePreviewJson?: string | null
  events: AgentTaskEventDto[]
  /** CARD-0256. Machine-readable class of failureReason when one was assigned. */
  failureCode?: string | null
  /** CARD-0033. Non-null iff status is Blocked. */
  blocked?: BlockedContextDto | null
  /** CARD-0294 S1. The caller's standing authority, or null when none was given. */
  standingAuthority?: string | null
  /** CARD-0294 S3's stored switch. The fire-once auto-continue is a follow-on. */
  autoContinueOnWait?: boolean
  /** CARD-0146: parsed `next:` token. Null when the block was missing or unrecognised. */
  nextStage?: PipelineHandoffKind | null
  /** CARD-0146: parsed `handoff:` line, clipped at 400 characters. */
  nextHandoff?: string | null
  /** CARD-0330: the distiller's text, when one ran. */
  distilledResult?: string | null
  reviewEvidence?: {
    id: string
    subjectTaskId: string
    reviewedSourceSha: string
    reviewedSourceRef?: string | null
    reviewedRepositoryPath?: string | null
    outcome: string
  } | null
  /** CARD-0544. Null for historical and non-Code/Review tasks; never shown as Full. */
  verification?: VerificationProfileDto | null
  /** CARD-1610. Present when a Failed task still has an unreleased session. */
  failedSession?: {
    summary: string
    activity: string
    taskId: string | null
    cardId: string | null
    sessionId: string | null
    failureSource: string | null
    noticeState: string | null
  } | null
  /** CARD-1610. Present while a Working session is held at its ceiling awaiting Continue/Extend. */
  ceilingHold?: CeilingHoldDto | null
  /** CARD-1610 S4a. The declared and the dispatch-resolved ceiling. */
  ceilingBudget?: CeilingBudgetDto | null
  /** CARD-1610. Newest 32 supervision notices for this task, any attempt. */
  supervisionNotices?: TaskSupervisionNoticeDto[]
}

/** CARD-1610. A Working ceiling hold the operator answers with Continue or Extend. */
export interface CeilingHoldDto {
  episodeId: string
  heldAt: string
  attempt: number
  sessionStartedAt: string
  initialMinutes: number
  initialSource: string
  nextCeilingMinutes: number
  lastTranscriptKind: string | null
  lastTranscriptAgeSeconds: number | null
  phaseKind: string | null
  phaseLimitMinutes: number | null
  phaseDeadlineAt: string | null
  capReached: boolean
  question: string
}

/** CARD-1610 S4a. Resolved fields stay null until dispatch; Retry clears them. */
export interface CeilingBudgetDto {
  requestedMinutes: number | null
  requestedReason: string | null
  resolvedMinutes: number | null
  resolvedSource: string | null
  nextCeilingMinutes: number | null
  absoluteCapMinutes: number
}

export type CeilingAction = 'Continue' | 'Extend'

/** CARD-1610 S4a. The exclusive typed body: never a message, origin or round. */
export interface CeilingDecision {
  id: string
  ceilingAction: CeilingAction
  episodeId: string
  extendMinutes?: number
}

/** CARD-1610. One supervision notice row; reportLink is a transcript route, never report text. */
export interface TaskSupervisionNoticeDto {
  id: string
  purpose: string
  state: string
  reasonCode: string | null
  attempt: number
  recipientSessionId: string | null
  queueMessageId: string | null
  toldAt: string | null
  confirmingPromptSequence: number | null
  reportDigest: string | null
  reportLink: string | null
}

/** CARD-0544. Commissioned ordinary-verification round. */
export type VerificationRound = 'Final' | 'Interim'

/** CARD-0544. Committed selection-table reference an Interim round was admitted with. */
export interface VerificationSelectionReference {
  artifactPath: string | null
  artifactCommitSha: string | null
  section: string | null
}

/** CARD-0544. Read-only profile the server reports for a task. */
export interface VerificationProfileDto {
  version: number
  round: VerificationRound
  subjectTaskId: string | null
  baselineOutcomeId: string | null
  baselineReviewedSha: string | null
  selection: VerificationSelectionReference | null
  finalReviewPending: boolean
  ownerRequiresFinalReview: boolean
  holdReason: string | null
  readinessRecordedAt: string | null
}

/** CARD-0146. The `next:` token a stage-role report declared. */
export type PipelineHandoffKind =
  | 'Investigate'
  | 'Plan'
  | 'TestDesign'
  | 'Mutation'
  | 'Code'
  | 'Review'
  | 'Land'
  | 'Decide'
  | 'None'

/** Fleet-wide header counters; unlike the board list, these never use its history window. */
export interface AgentTaskListSummaryDto {
  active: number
  blocked: number
  runs: number
  totalCostUsd: number
  byStatus: Partial<Record<AgentTaskStatus, number>>
}

/** Why a queued pipeline row has not dispatched (CARD-0304 / CARD-0031). */
export type AgentTaskPipelineQueueReason =
  | 'sharedCheckoutLease'
  | 'siblingLandInFlight'
  | 'concurrencyCap'
  | 'routingPinNotBefore'
  | 'repositoryLease'
  | 'remotePrep'
  | 'siblingInspection'
  | 'hostBudget'
  | 'awaitingDispatch'

export type RoutingPinProvenance = 'Auto' | 'Human'
export type RoutingPinStrength = 'Preferred' | 'Required'

export interface RoutingPinRefDto {
  id: string
  cardId: string | null
  cardIdentifier: string | null
  role: AgentTaskRole
  provenance: RoutingPinProvenance
  strength: RoutingPinStrength
  agentKind: AgentKind | null
  modelLevel: AgentModelLevel | null
  notBefore: string | null
  reason: string
  /** CARD-0322. Head is agentKind/modelLevel; count is the pin's list length. */
  candidateCount?: number
}

export interface AgentTaskPipelineCardRefDto {
  id: string
  identifier: string
  title: string
}

export interface AgentTaskPipelineHolderDto {
  taskId: string
  shortId: string
  title: string
}

export interface AgentTaskPipelineInFlightDto {
  taskId: string
  shortId: string
  title: string
  status: AgentTaskStatus
  card: AgentTaskPipelineCardRefDto | null
  agentName: string | null
  dispatchedAt: string | null
  lastActivityAt: string
  /** CARD-0301. Absent on a server that predates S1. */
  agentKind?: AgentKind
  modelLevel?: AgentModelLevel
  workspace?: WorkspaceMode
}

export interface AgentTaskPipelineQueuedDto {
  taskId: string
  shortId: string
  title: string
  card: AgentTaskPipelineCardRefDto | null
  createdAt: string
  queueReason: AgentTaskPipelineQueueReason
  heldBy: AgentTaskPipelineHolderDto[]
  /** CARD-0301. Absent on a server that predates S1. */
  agentKind?: AgentKind
  modelLevel?: AgentModelLevel
  workspace?: WorkspaceMode
}

export interface AgentTaskPipelineBlockedDto {
  taskId: string
  shortId: string
  title: string
  card: AgentTaskPipelineCardRefDto | null
  createdAt: string
  /** CARD-0301. Absent on a server that predates S1. */
  agentKind?: AgentKind
  modelLevel?: AgentModelLevel
  /** CARD-0090: this Blocked row is routing-exhausted, not a question. */
  routingExhausted?: boolean
}

export interface AgentTaskPipelineReadyDto {
  card: AgentTaskPipelineCardRefDto
  sourcePlanTaskId: string
  sourcePlanShortId: string
  readySince: string
  deliverablePath: string
  deliverableRef: string | null
  routingPin?: RoutingPinRefDto | null
  /** CARD-0146 S4. The settled stage-role task that declared this ready. Absent on a pre-S4 server. */
  sourceRole?: AgentTaskRole
  /** CARD-0146 S4. The source task's handoff line. Null on the legacy Plan→Code bridge. */
  handoff?: string | null
  rank: number
}

export interface AgentTaskPipelineBacklogItemDto {
  cardId: string
  boardId: string
  identifier: string
  title: string
  rank: number
  position: number | null
}

export interface AgentTaskPipelineBacklogDto {
  total: number
  items: AgentTaskPipelineBacklogItemDto[]
}

export interface AgentTaskPipelineStageDto {
  role: AgentTaskRole
  recommendedInFlight: number | null
  inFlightCount: number
  atOrAboveRecommendation: boolean
  inFlight: AgentTaskPipelineInFlightDto[]
  queued: AgentTaskPipelineQueuedDto[]
  blocked: AgentTaskPipelineBlockedDto[]
  ready: AgentTaskPipelineReadyDto[]
  routingPin?: RoutingPinRefDto | null
}

export interface AgentTaskPipelineDto {
  asOf: string
  runners?: SessionRunnerCatalogueEntry[]
  recommendationsAreAdvisory: boolean
  maxConcurrentTasks: number
  inFlightAgainstCap: number
  stages: AgentTaskPipelineStageDto[]
  investigateBacklog: AgentTaskPipelineBacklogDto
}

export interface CreateAgentTaskRequest {
  sourceLandingOperationId?: string | null
  goal: string
  title?: string | null
  kind?: AgentTaskKind
  role?: AgentTaskRole
  /** Null takes the role policy's tier — which is the whole point of picking a role. */
  modelLevel?: AgentModelLevel | null
  /**
   * Null lets the server decide: workers run Shared; an orchestrator gets its own worktree unless
   * it already has its own location. An explicit value is honoured — with a warning when it puts
   * an orchestrator in its caller's directory.
   */
  workspace?: WorkspaceMode | null
  workingDirectory?: string | null
  scope?: string | null
  /**
   * Arm the PreToolUse deny hook in an orchestrator's worktree (blocks direct Edit/Write —
   * "delegate this instead"). Null follows the server's config default.
   */
  denyDirectEdits?: boolean | null
  /**
   * Bypass the subscription-quota launch gate. A 409 `subscription_quota_low` is the
   * refusal; re-send with this true to queue anyway.
   */
  ignoreSubscriptionQuota?: boolean
  /**
   * Bypass the model-availability create 409. Queues the task; dispatch still waits
   * for the hold to clear. Start never honours this flag.
   */
  ignoreModelDisabled?: boolean
  /** CARD-0294 S1. The caller's own words for what this task is already authorised to do. */
  authority?: string | null
  /** CARD-0294 S3's switch; refused without authority. */
  autoContinue?: boolean
  /** CARD-0710. Omitted inherits the card or follow-up. */
  requiredPlatform?: 'Any' | 'Windows' | 'Linux' | null
  /** Omitted is automatic placement. desktop/local is the desktop. */
  runnerId?: string | null
  worktreeBaseTask?: string | null
  freshWorktree?: boolean
}

export interface AgentTaskCreatedDto {
  id: string
  shortId: string
  status: AgentTaskStatus
  modelLevel: AgentModelLevel
  /** Set when the creation was legal but risky — surface it, the caller can still reconsider. */
  warning: string | null
  /**
   * True when the report will not be routed anywhere — `ReplyTo == None`, i.e. the caller had no
   * token and so no parent task or session to report back to. The result only lands on the board
   * (CARD-0020 S1). Optional: a server that predates the field simply omits it.
   */
  noReplyRouting?: boolean
  /**
   * CARD-0352. True when create stored the Goal-first-line fallback and queued antiphon-diagnose
   * to replace the title. Optional: a server that predates the field simply omits it.
   */
  titleDiagnosisQueued?: boolean
  requiredPlatform?: 'Any' | 'Windows' | 'Linux'
  runnerId?: string | null
  requirementSource?: string | null
  observedPlatform?: string | null
  worktreeBase?: {
    decision: 'Target' | 'Continue' | 'WaitForLand' | 'Ambiguous' | 'Unknown'
    fallbackRef: string
    sourceTaskId?: string | null
    sourceBranch?: string | null
    sourceSha?: string | null
    warnings?: string[] | null
    reason?: string | null
    totalCandidates?: number
    inspectedCandidates?: number
    gitCommands?: number
    landingTarget?: string | null
    observedAt?: string | null
  } | null
}

/**
 * Role → tier, the fallback for the server's RolePolicy while GET /api/role-policy is loading or has
 * failed (CARD-0097 D-8; C097 V18). The delegate modal reads the server row once it loads.
 */
export const AGENT_TASK_ROLES: Array<{
  value: AgentTaskRole
  label: string
  use: string
  level: AgentModelLevel
}> = [
  { value: 'Investigate', label: 'Investigate', use: 'measure, reproduce, confirm a mechanism', level: 'High' },
  { value: 'Plan', label: 'Plan', use: 'decompose, design, choose an approach', level: 'Frontier' },
  { value: 'Mutation', label: 'Mutation', use: 'run positive controls against committed code', level: 'Low' },
  { value: 'TestDesign', label: 'Test design', use: 'name the assertions and positive controls', level: 'Frontier' },
  { value: 'Code', label: 'Code', use: 'write or change code', level: 'Frontier' },
  { value: 'Review', label: 'Review', use: 'judge whether logic is correct', level: 'Frontier' },
  { value: 'Debug', label: 'Debug', use: 'find out why something is broken', level: 'High' },
  { value: 'Coverage', label: 'Coverage', use: 'check what a change missed', level: 'High' },
  { value: 'Merge', label: 'Merge', use: 'resolve a conflict left by a worktree task', level: 'High' },
  { value: 'Docs', label: 'Docs', use: 'prose, markdown, comments', level: 'Medium' },
  { value: 'Commit', label: 'Commit', use: 'git add/commit/push/branch, PRs', level: 'Medium' },
  { value: 'Test', label: 'Test', use: 'run a suite or build and report what failed', level: 'Low' },
  { value: 'Deploy', label: 'Deploy', use: 'run a script, restart a service, check health', level: 'Low' },
  { value: 'Custom', label: 'Custom', use: 'anything else', level: 'High' },
]

export const agentTaskKeys = {
  list: (includeChecks = false, options: AgentTaskListOptions = {}) =>
    [
      'agentTasks',
      'list',
      includeChecks,
      options.since ?? null,
      options.status?.join(',') ?? null,
      options.landPending ?? false,
      ...scopeCacheKey(options),
    ] as const,
  summary: (options: AgentTaskScopeOptions = {}) =>
    ['agentTasks', 'summary', ...scopeCacheKey(options)] as const,
  detail: (id: string) => ['agentTasks', 'detail', id] as const,
  pipeline: () => ['agentTasks', 'pipeline'] as const,
}

function scopeCacheKey(options: AgentTaskScopeOptions) {
  const unscoped = options.unscoped && options.unscoped !== 'exclude' ? options.unscoped : null
  return [options.projectId ?? null, options.boardId ?? null, unscoped] as const
}

/** Seven days is the shipped Delegation:DefaultWindowDays setting. */
export const DELEGATIONS_DEFAULT_WINDOW_DAYS = 7

/** Settled tasks this recent still sit on the active board (the *Just settled* lane). */
export const DELEGATIONS_ACTIVE_GRACE_MINUTES = 60

export interface AgentTaskListOptions extends AgentTaskScopeOptions {
  /** `default` / `active` resolve when each request runs, keeping the window rolling without cache-key churn. */
  since?: string | 'default' | 'active'
  status?: AgentTaskStatus[]
  /** Select pending landing requests, composed with the other list filters. */
  landPending?: boolean
}

function appendScope(query: URLSearchParams, options: AgentTaskScopeOptions) {
  if (options.projectId) query.set('projectId', options.projectId)
  if (options.boardId) query.set('boardId', options.boardId)
  if (options.unscoped && options.unscoped !== 'exclude') query.set('unscoped', options.unscoped)
}

function queryForAgentTasks(includeChecks: boolean, options: AgentTaskListOptions): string {
  const query = new URLSearchParams()
  if (includeChecks) query.set('includeChecks', 'true')
  if (options.landPending) query.set('landPending', 'true')
  if (options.since) {
    const since =
      options.since === 'default'
        ? new Date(Date.now() - DELEGATIONS_DEFAULT_WINDOW_DAYS * 24 * 60 * 60 * 1000).toISOString()
        : options.since === 'active'
          ? new Date(Date.now() - DELEGATIONS_ACTIVE_GRACE_MINUTES * 60 * 1000).toISOString()
          : options.since
    query.set('since', since)
  }
  if (options.status?.length) query.set('status', options.status.join(','))
  appendScope(query, options)
  const suffix = query.toString()
  return suffix ? `/agent-tasks?${suffix}` : '/agent-tasks'
}

function queryForAgentTaskSummary(options: AgentTaskScopeOptions): string {
  const query = new URLSearchParams()
  appendScope(query, options)
  const suffix = query.toString()
  return suffix ? `/agent-tasks/summary?${suffix}` : '/agent-tasks/summary'
}

/**
 * The delegations board. `includeChecks` surfaces specialist rows (Check, Distill, Diagnose),
 * which the server hides by default — one exists per interpreted check-in and none of them is
 * anybody's delegated work, so the board would otherwise drown in them on a busy fleet.
 */
export function useAgentTasks(includeChecks = false, options: AgentTaskListOptions = {}) {
  return useQuery({
    queryKey: agentTaskKeys.list(includeChecks, options),
    queryFn: () => apiGet<AgentTaskListEnvelopeDto>(queryForAgentTasks(includeChecks, options)),
    // SignalR invalidates on every task change; this only covers a dropped connection.
    refetchInterval: 15_000,
    staleTime: 5_000,
    placeholderData: keepPreviousData,
  })
}

export function useAgentTaskListSummary(options: AgentTaskScopeOptions = {}) {
  return useQuery({
    queryKey: agentTaskKeys.summary(options),
    queryFn: () => apiGet<AgentTaskListSummaryDto>(queryForAgentTaskSummary(options)),
    refetchInterval: 15_000,
    staleTime: 5_000,
    placeholderData: keepPreviousData,
  })
}

/**
 * Fleet-wide pipeline projection (CARD-0304 / CARD-0031). SignalR already invalidates this key
 * (`AgentTaskChanged`, `AgentQueueChanged`, `SessionFinished`); the interval covers a dropped
 * connection. Nobody on Home should block on this — a failed fetch is "no enrichment".
 */
export function usePipeline(enabled = true) {
  return useQuery({
    queryKey: agentTaskKeys.pipeline(),
    queryFn: () => apiGet<AgentTaskPipelineDto>('/agent-tasks/pipeline'),
    refetchInterval: 15_000,
    staleTime: 5_000,
    enabled,
  })
}

export function useAgentTask(id: string | null) {
  return useQuery({
    queryKey: agentTaskKeys.detail(id ?? ''),
    queryFn: () => apiGet<AgentTaskDetailDto>(`/agent-tasks/${id}`),
    enabled: !!id,
  })
}

/** Invalidate the board and the open drawer together — an action changes both. */
function useTaskMutation<TVariables, TResult>(
  mutationFn: (variables: TVariables) => Promise<TResult>,
) {
  const queryClient = useQueryClient()
  return useMutation({
    mutationFn,
    onSuccess: () => {
      // The PREFIX, not agentTaskKeys.list() — that would invalidate only the default board and
      // leave an open includeChecks view stale.
      queryClient.invalidateQueries({ queryKey: ['agentTasks', 'list'] })
      queryClient.invalidateQueries({ queryKey: ['agentTasks', 'summary'] })
      queryClient.invalidateQueries({ queryKey: ['agentTasks', 'detail'] })
    },
  })
}

export function useCreateAgentTask() {
  return useTaskMutation((request: CreateAgentTaskRequest) =>
    apiPost<AgentTaskCreatedDto>('/agent-tasks', request),
  )
}

export function useCancelAgentTask() {
  return useTaskMutation((id: string) => apiPost<AgentTaskSummaryDto>(`/agent-tasks/${id}/cancel`, {}))
}

/**
 * CARD-0547: `abandonCommitRecovery` discards an unresolved commit-recovery obligation by name;
 * without it the server refuses such a retry with 409 `commit_recovery_pending`.
 */
export function useRetryAgentTask() {
  return useTaskMutation((target: string | { id: string; abandonCommitRecovery?: boolean }) => {
    const { id, abandonCommitRecovery } = typeof target === 'string' ? { id: target, abandonCommitRecovery: false } : target
    return apiPost<AgentTaskSummaryDto>(`/agent-tasks/${id}/retry`, { abandonCommitRecovery: abandonCommitRecovery ?? false })
  })
}

export function useEscalateAgentTask() {
  return useTaskMutation(({ id, modelLevel }: { id: string; modelLevel?: AgentModelLevel }) =>
    apiPost<AgentTaskSummaryDto>(`/agent-tasks/${id}/escalate`, { modelLevel: modelLevel ?? null }),
  )
}

/** First read wins, so a subsequent open never rewrites the operator-visible timestamp. */
export function useMarkAgentTaskRead() {
  return useTaskMutation((id: string) => apiPost<AgentTaskSummaryDto>(`/agent-tasks/${id}/read`, {}))
}

/** Answer a Blocked delegate's question. Taking the work back is the failure mode this prevents. */
export function useReplyToAgentTask() {
  return useTaskMutation(
    ({
      id,
      message,
      round,
      origin,
    }: {
      id: string
      message: string
      round?: number
      origin?: AnswerOrigin
    }) =>
      apiPost<AgentTaskSummaryDto>(`/agent-tasks/${id}/reply`, {
        message,
        origin: origin ?? 'Web',
        ...(round != null ? { round } : {}),
      }),
  )
}

/**
 * CARD-2932 review round 3: a job's message box addresses the TASK, not a session. The server carries the task to
 * delivery and picks its current worker; a task that is settled, blocked or between workers refuses (409) and nothing is
 * sent. The box keeps the text and asks the pane to read the job again.
 */
export interface TaskMessageTarget {
  taskId: string
  onWorkerChanged: () => void
}

/** `POST /agent-tasks/{id}/refine`: tell a running task something (queued until its turn ends, or `now`). */
export function refineAgentTask(taskId: string, message: string, now: boolean) {
  return apiPost<AgentTaskSummaryDto>(`/agent-tasks/${taskId}/refine`, { message, now })
}

/**
 * CARD-1610 S4a: answer a ceiling hold. Never `useReplyToAgentTask`: that adds message/origin, which the
 * server refuses beside a typed action. The session continues; nothing is typed into it.
 */
export function useCeilingDecision() {
  return useTaskMutation(({ id, ...decision }: CeilingDecision) =>
    apiPost<AgentTaskSummaryDto>(`/agent-tasks/${id}/reply`, decision),
  )
}

/** CARD-0294 S1: replay the standing authority given at dispatch as the answer. */
export function useContinueAgentTask() {
  return useTaskMutation(({ id, origin }: { id: string; origin?: AnswerOrigin }) =>
    apiPost<AgentTaskSummaryDto>(`/agent-tasks/${id}/continue`, { origin: origin ?? 'Web' }),
  )
}

/** CARD-0330 S4: flag a distillation Lost / Noisy / Good. */
export function useDistillationFeedback() {
  return useTaskMutation(
    ({ id, verdict, note }: { id: string; verdict: 'Lost' | 'Noisy' | 'Good'; note?: string }) =>
      apiPost<void>(`/agent-tasks/${id}/distillation/feedback`, { verdict, note: note ?? null }),
  )
}

/** CARD-0090: explicit kind/level that ends chain governance. */
export function useRerouteAgentTask() {
  return useTaskMutation(
    ({ id, agentKind, modelLevel }: { id: string; agentKind: AgentKind; modelLevel: AgentModelLevel }) =>
      apiPost<AgentTaskSummaryDto>(`/agent-tasks/${id}/reroute`, { agentKind, modelLevel }),
  )
}
