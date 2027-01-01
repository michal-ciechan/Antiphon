import type { OpenTelemetryDocument } from '@evilmartians/agent-prism-types'
import { apiDelete, apiGet, apiPost, apiPut } from './client'
import type { PolicyJson } from './reviewPolicy'

/**
 * Review engine API (docs/features/012-review-engine/api.md, contract v0.5). Types mirror the
 * contract exactly; enums are the server's PascalCase strings. The client builds against the
 * `ReviewApi` seam so the in-memory fake (features/review/fake) and the HTTP implementation below
 * are interchangeable. HTTP is the default; `reviewApiMode()` picks the fake only on request. The
 * hooks are in features/review.
 *
 * Not to be confused with `./review.ts`, which is the agent files-review surface.
 */

// ---------------------------------------------------------------- enums

/** GitHub #283: one awaited check on the head. */
export interface ReviewRunCheckDto {
  name: string
  state: 'passed' | 'failed' | 'pending' | 'expected'
  url: string | null
  /** GitHub #337: the code host's line about the check (a status's description, a check run's title), e.g. "requires 2 approvals (1 so far)". */
  description?: string | null
  /** GitHub #337: a waiting check whose description speaks of approvals: it turns green only once enough people approve. */
  waitsForApprovals?: boolean
}

/** CARD-2540 (GitHub #297): automatic rounds on the run's PR are paused: who paused them, since when, and why (null when no reason). */
export interface ReviewRunPauseDto {
  by: string
  at: string
  reason?: string | null
  /** GitHub #297: when the pause resumes by itself; null when it stays until someone resumes it. */
  until?: string | null
}

/** GitHub #283: a run's required checks as last read: passed, pending, failed, none (nothing required) or off (WaitForChecks off). */
export interface ReviewRunChecksDto {
  headSha: string
  state: 'passed' | 'pending' | 'failed' | 'none' | 'off'
  passed: number
  total: number
  summary: string
  readAt: string
  checks: ReviewRunCheckDto[]
  /** GitHub #333: the checks could not be read ("CI unknown"); a refresh or a poll reads them again. */
  unknown?: boolean
  /** GitHub #333: for a run behind the PR head, the checks on the latest head, read beside the reviewed head's. */
  latest?: ReviewRunChecksDto | null
  /** GitHub #337: the bot approved this head under WaitForChecks watch and the run keeps reading its checks. */
  watching?: boolean
}

export type ReviewHost = 'GitHub' | 'Local'
export type ReviewRunStatus =
  | 'Queued'
  | 'Running'
  | 'AwaitingFixes'
  | 'AtGate'
  | 'Approved'
  | 'AwaitingMerge'
  /** GitHub #282: a clean round waits for the PR's required status checks before bot approval. */
  | 'AwaitingChecks'
  | 'Merged'
  | 'Closed'
  | 'SkippedBudget'
  | 'Failed'
export type ReviewStage =
  | 'Intake'
  | 'Categorise'
  | 'Select'
  | 'Review'
  | 'Collate'
  | 'Verify'
  | 'Publish'
  | 'AwaitingFixes'
  | 'HumanGate'
  | 'Approval'
  | 'BranchMaintenance'
  | 'Done'
export type NodeKind = 'Code' | 'Decision' | 'Completion' | 'Agent' | 'FanOut' | 'Join' | 'Gate' | 'Wait' | 'Prompt' | 'Extension' | 'Command'
/** `FailedContinued`: the step failed and its onFailure: continue policy let the run go on. */
export type NodeStatus = 'Pending' | 'Running' | 'Succeeded' | 'Failed' | 'Skipped' | 'Waiting' | 'NotReached' | 'FailedContinued' | 'Superseded'
export type Severity = 'Nit' | 'Minor' | 'Major' | 'Blocker'
export type FindingStatus = 'Open' | 'WillFix' | 'Fixed' | 'Disputed' | 'Dismissed' | 'Deferred' | 'Outdated' | 'Accepted'
export type SyncState = 'NotApplicable' | 'Pending' | 'Synced' | 'Failed'
export type FindingAction = 'WillFix' | 'Fixed' | 'Dismiss' | 'Dispute' | 'Question' | 'Defer' | 'NotABlocker' | 'Reply'
export type ReasonCategory =
  | 'FalsePositive'
  | 'ByDesign'
  | 'OutOfScope'
  | 'AcceptedRisk'
  | 'FixLater'
  | 'Duplicate'
  | 'StylePreference'
export type DismissScope = 'Instance' | 'Path' | 'Repo' | 'Team'
/** `MergeGate` (v0.6): after the approval a person confirms the merge; off per repo (`Review:Policy:GatesOff:merge-gate`). */
export type GateKind = 'ReviewGate' | 'ApprovalGate' | 'DisputedFindings' | 'LearnProposal' | 'MergeGate'
export type GateDecision = 'Approve' | 'AnotherRound' | 'Close'
export type QueueItemStatus = 'Unassigned' | 'Assigned' | 'InProgress' | 'Done'
export type Transport = 'Http' | 'Seat' | 'OneShot'
export type WaitingOn = 'Author' | 'Humans' | 'Bot'
export type SlaState = 'Ok' | 'Warn' | 'Breached'
/** GitHub #288: MyPrs is the viewer's own PRs waiting on others; Mine and Teams leave those out. */
export type QueueScope = 'Mine' | 'Teams' | 'MyPrs' | 'All'
export type CodeOwnerKind = 'Team' | 'User'
export type DiagnosticSeverity = 'Error' | 'Warning'
/**
 * What started an iteration. Open-ended on the wire; these are the values the engine emits today:
 * `manual` is a manual intake, `push` a Refresh (or webhook) that saw a new head, `recheck` a
 * Refresh of a failed run with the same head.
 */
export type ReviewIterationTrigger = 'opened' | 'manual' | 'push' | 'recheck' | 'another-round' | 'base-moved' | (string & {})
/** Problem Details `code` on a 503 from intake or Refresh when the code host fails (contract v0.2). */
export type ReviewCodeHostErrorCode = 'review_code_host_rejected' | 'review_code_host_rate_limited' | 'review_code_host_unavailable' | 'review_code_host_too_large'

// ---------------------------------------------------------------- DTOs

/** GitHub #346: one person a signal named (requested-by, co-authored-by, commit-author, ticket, branch), with what it read. */
export interface ReviewAuthorCandidateDto {
  login: string
  signal: string
  evidence: string
}

/** GitHub #346: the stored author resolution of a PR a service account opened. */
export interface ReviewAuthorResolutionDto {
  /** the deciding signal, model or unknown */
  by: string
  candidates: ReviewAuthorCandidateDto[]
  modelPick: string | null
  modelConfidence: number | null
  /** why no model chose when the signals named several people */
  modelProblem: string | null
  /** why the commits were not read */
  commitsProblem: string | null
  at: string
}

export interface ReviewSubjectDto {
  id: string
  host: ReviewHost
  /** owner/name */
  repo: string
  prNumber: number | null
  title: string
  url: string | null
  authorLogin: string
  authorDisplayName: string | null
  /**
   * GitHub #346: how the author of a PR a service account opened was resolved: requested-by, co-authored-by, commit-author, ticket,
   * branch, model or unknown (no signal named anyone; the author stays the service account). Null for a PR a person opened.
   */
  authorResolvedBy: string | null
  /** the account that opened the PR; differs from authorLogin when the author was resolved */
  openedByLogin: string
  baseRef: string
  headRef: string
  baseSha: string
  headSha: string
  /** code owners of the changed paths */
  owners: CodeOwnerDto[]
  /** where the owners came from, e.g. "CODEOWNERS (.github/CODEOWNERS)" or "no CODEOWNERS and no fallback configured" (GitHub #75); on run detail only */
  ownersSource?: string | null
  /**
   * The immutable repository identity `issuer|id` a repository-scoped workflow save names. The server
   * does not send it yet (GH-62 S2 follow-up); without it only the instance scope can be saved.
   */
  repositoryKey?: string | null
  /** GitHub #280: the PR's labels as intake last read them. Absent from an older server. */
  labels?: string[]
  /** GitHub #280: the PR was a draft when intake last read it. */
  isDraft?: boolean
  /** GitHub #280: the size bucket of the counted changed lines (XS, S, M, L, XL); null before intake measured it. */
  size?: string | null
  /** GitHub #346: every person a signal named, and the model's pick when it chose; null when the author was not resolved. */
  authorResolution?: ReviewAuthorResolutionDto | null
}

export interface CodeOwnerDto {
  kind: CodeOwnerKind
  name: string
}

/** 1-5 each. The whole object is null while the run is not categorised. */
export interface BlastRadiusDto {
  reach: number
  externalContract: number
  data: number
  rollbackAtRelease: number
  reversalAfterMonths: number
  exposure: number
}

export interface ReviewRunSummaryDto {
  id: string
  subject: ReviewSubjectDto
  status: ReviewRunStatus
  stage: ReviewStage
  round: number
  botOnlyRounds: number
  needsHumanApproval: boolean | null
  openFindings: number
  openBlockers: number
  /** GitHub #267: open findings placed below their round's bar (not posted, not blocking); part of openFindings. Absent from an older server. */
  openBelowBar?: number
  /** GitHub #267: open worth-advice majors (WorthAdviceBelow), not blocking; part of openFindings. Absent from an older server. */
  openAdvice?: number
  /** GitHub #280: open majors, minors and nits (with openBlockers, the open findings by severity). Absent from an older server. */
  openMajors?: number
  openMinors?: number
  openNits?: number
  /** distinct resolved models used, e.g. 'jev-1.14.0', 'gpt-5.6-luna' */
  models: string[]
  /** actual + estimated */
  costUsd: number
  /** metered API calls */
  costActualUsd: number
  /** seat API-equivalent (not billed) */
  costEstimatedUsd: number
  /** GitHub #279: what reviewer calls a push superseded (or a close stopped) spent; part of costUsd */
  costSupersededUsd?: number
  blastRadius: BlastRadiusDto | null
  startedAt: string
  updatedAt: string
  waitingOn: WaitingOn | null
  activeExecutions?: { nodeId: string; itemKey: string | null; startedAt: string | null }[]
  /** GitHub #90: the gate the run is parked on, or null */
  openGate?: ReviewOpenGateDto | null
  /** GitHub #226: the run's owner teams the viewer belongs to; absent when unknown (every owner team is shown). */
  viewerTeams?: string[] | null
  /** GitHub #281: the keys of the viewer's configured and own sections the run matches, in order; absent when the viewer has none. */
  sections?: string[] | null
  /** GitHub #283: the required checks on the head as the await-checks wait last read them (GitHub #282). */
  checks?: ReviewRunChecksDto | null
  /** GitHub #283: no open finding above the bar and every required check passed on the head. */
  clean?: boolean
  /** GitHub #88: a dry run sends nothing to the code host */
  dryRun?: boolean
  behindHeadSha?: string | null
  behindSince?: string | null
  /** GitHub #297: how many commits the behind head adds to the reviewed one; null when not behind or not read. */
  behindCommits?: number | null
  /** GitHub #308: the debounced round a push is waiting for; absent when none is pending. */
  pendingRound?: ReviewPendingRoundDto | null
  triggerPolicyReason?: string | null
  /** CARD-2540 (GitHub #297): automatic rounds on the PR are paused; null when they are not (and on a dry run). */
  paused?: ReviewRunPauseDto | null
  /** GitHub #118: the run's model-call cache directive ('use', 'refresh', 'bypass'); absent or null is 'use' */
  modelCache?: ModelCacheDirective | null
  /** GitHub #157: the credential profile the run's model calls use; absent or null is 'Default' */
  credentialProfile?: string | null
  /** GitHub #165: the eval this run is a case run of; absent or null for any other run */
  eval?: ReviewRunEvalDto | null
  /** GitHub #285: a failed run's reason (the failed node and the first line of what it reported). */
  failureReason?: string | null
  /** GitHub #293: a queued run's place in the review executor's queue; absent for any other run. */
  queue?: ReviewRunQueueDto | null
  /** GitHub #344: the viewer ignores the run's pull request (their sections leave it out unless set to show ignored). */
  ignoredByMe?: boolean
  /** GitHub #344: how many people ignore the run's pull request now. */
  ignoreCount?: number
  /** GitHub #344: who ignores the run's pull request now, oldest first. */
  ignoredBy?: ReviewIgnoreDto[]
  /** GitHub #344: why the viewer's ignore came back (`Review:Queue:IgnoreUntil`), shown as "back: ..."; absent while it holds. */
  ignoreBack?: string | null
}

/** GitHub #344: one person ignoring a pull request in their review queue (lower-case login). */
export interface ReviewIgnoreDto {
  login: string
  displayName?: string | null
  at: string
}

/**
 * GitHub #293: where a queued run stands among the instance's queued runs, in the executor's claim order (live runs first). `ahead`
 * counts the queued runs before it, `liveAhead` the live ones among them; `waiting` says what it waits for.
 */
export interface ReviewRunQueueDto {
  position: number
  ahead: number
  liveAhead: number
  waiting: string
}

/** GitHub #165: a case run's eval labels. */
export interface ReviewRunEvalDto {
  evalId: string
  suite: string
  case: string
  variant: string | null
  repeat: number
}

/** GitHub #118: how a run uses an active model-call cache. */
export type ModelCacheDirective = 'use' | 'refresh' | 'bypass'

/** GitHub #118: what the model-call cache did for an execution's calls. */
export type ModelCacheStatus = 'hit' | 'miss' | 'bypassed'

/** GitHub #90: which gate a parked run waits on, with a readable title. */
/** GitHub #227: one reason a gate or approval waits for a person, as data; a check reason carries the check's id, title and severity. */
export interface GateReasonDto {
  kind: 'check-requires-human' | 'check-unverified' | 'text' | 'disputed-finding'
  text: string
  checkId?: string | null
  title?: string | null
  severity?: string | null
  /** GitHub #228: the disputed finding a 'disputed-finding' reason is about (F1). */
  findingKey?: string | null
  /**
   * GitHub #336: how the listed finding was settled, once it was: the status it moved to ('dismissed', 'accepted', 'fixed', 'open', ...,
   * 'removed'), or the decision taken on it on the gate ('upheld', 'kept', 'closed'). Absent while it waits for a decision.
   */
  settled?: string | null
  /** GitHub #336: who settled it (a login), when known. */
  settledBy?: string | null
  settledAt?: string | null
}

export interface ReviewOpenGateDto {
  id: string
  kind: GateKind
  nodeId: string | null
  title: string
  assignee: string | null
  openedAt: string
  /** The list includes rights on human gates with a behind head or pending round. Older servers omit them. */
  allowedDecisions?: GateDecision[] | null
  viewerCanDecide?: boolean | null
  viewerCannotDecideReason?: string | null
  /** GitHub #226: the assignee's login (the gate's claim); null when unassigned. */
  assigneeLogin?: string | null
  /** GitHub #226: the logins the gate's open ask is addressed to by name. */
  addressedTo?: string[]
  /**
   * GitHub #361: the logins the gate's open ask names for themselves (assigned to the gate, or a named code owner); `addressedTo` also
   * holds team members and the starter fallback. Only these put the run in "Mine: waiting for me". Older servers omit it.
   */
  addressedPersonally?: string[]
  /** GitHub #227: why the gate waits for a person, as data. */
  reasonDetails?: GateReasonDto[]
  /** GitHub #287: the team the gate waits on; owner chips beside it show it once, highlighted. */
  teamKey?: string | null
  /** GitHub #334: the approval recorded on this open gate, including any later dismissal. */
  hostApproval?: ReviewHostApprovalNote | null
}

/** GitHub #88: one write a dry run would have sent to the code host. */
export interface DryRunWriteDto {
  at: string
  kind: string
  sha: string | null
  summary: string
  body?: string | null
  comments?: { path: string; line: number; body: string }[] | null
}

/** GitHub #145: which dry runs a bulk publish takes: `clean` has no open findings, `findings` has some. */
export type DryRunOutcomeFilter = 'any' | 'clean' | 'findings'

/** GitHub #145: `POST /api/review-runs/publish-dry-runs` query. */
export interface DryRunBulkPublishRequest {
  repo?: string | null
  maxAgeDays?: number | null
  outcome?: DryRunOutcomeFilter
  approve?: boolean
  preview?: boolean
}

/** GitHub #145: what happened to one dry run in a bulk publish. */
export type DryRunBulkResult =
  | 'would-publish'
  | 'published'
  | 'skipped-stale'
  | 'skipped-closed'
  | 'skipped-live'
  | 'skipped-superseded'
  | 'skipped-limit'
  | 'failed'

export interface DryRunPublishItemDto {
  runId: string
  /** GitHub #286: the pull request on the code host */
  url?: string | null
  repo: string
  prNumber: number
  title: string
  headSha: string | null
  startedAt: string
  outcome: 'clean' | 'findings'
  openFindings: number
  /** what is left to post, one line per write */
  writes: string[]
  result: DryRunBulkResult
  detail: string | null
}

export interface DryRunBulkPublishDto {
  preview: boolean
  approve: boolean
  items: DryRunPublishItemDto[]
  wouldPublish: number
  published: number
  skippedStale: number
  skippedClosed: number
  skippedOther: number
  failed: number
  truncated: boolean
}

/** GitHub #164: the per-call cap that stopped a reviewer call and the call's totals at the stop. */
export interface ReviewCallCapDto {
  limit: string
  reason: string
  turns?: number | null
  inputTokens: number
  costUsd: number
  minutes: number
}

export interface NodeExecutionDto {
  reviewerTaskId?: string | null
  id: string
  nodeId: string
  iteration: number
  kind: NodeKind
  status: NodeStatus
  /** fan-out item, e.g. the reviewer group 'security' */
  itemKey: string | null
  /** the outgoing edge label taken, e.g. 'moved', 'clean' */
  outcome: string | null
  provider: string | null
  model: string | null
  transport: Transport | null
  /** GitHub #120: the one-shot CLI profile that ran this execution ('claude-code', 'codex'). Absent or null otherwise. */
  cliName?: string | null
  /** GitHub #120: the version that CLI's executable reported. Absent or null when unknown. */
  cliVersion?: string | null
  /** GitHub #118: hit, miss or bypassed when the model-call cache was in play. Absent or null otherwise. */
  cacheStatus?: ModelCacheStatus | null
  /** GitHub #118: the cache key (SHA-256 hex) of the execution's first cached call. */
  cacheKey?: string | null
  /** GitHub #118: what the calls served from the cache cost when first made. */
  cacheSavedUsd?: number
  /** GitHub #136: the one-line reason for the cache status ("miss: cli.version 2.1.327 → 2.1.330; everything else equal"). */
  cacheReason?: string | null
  inputTokens: number
  outputTokens: number
  costUsd: number
  /**
   * GitHub #152: where costUsd came from: 'cli' (the CLI's own figure), 'price-table' (Review:Providers price row over the
   * recorded tokens), 'mixed' or 'unpriced' (no figure at all). Absent or null when not recorded.
   */
  costSource?: string | null
  /**
   * GitHub #152 follow-up: which table priced costUsd: a Review:Providers table's name (else its provider id), the CLI and version
   * whose built-in table did ('claude-code 2.1.261'), or both joined by ' + '. Absent or null when not recorded.
   */
  costTable?: string | null
  /**
   * GitHub #162: the provider prompt cache's part in the execution's calls: input tokens read from the cache, written to it and
   * sent uncached (each part of inputTokens). Absent or null when not recorded.
   */
  promptCacheReadTokens?: number | null
  promptCacheWriteTokens?: number | null
  uncachedInputTokens?: number | null
  /** GitHub #157: the credential profile this execution's model calls used; absent or null is 'Default' */
  credentialProfile?: string | null
  /**
   * GitHub #158: the fingerprints ('...abcd sha256:1a2b3c4d', comma-separated) of the keys this execution's calls used,
   * never a key; absent or null when none was recorded
   */
  credentialFingerprint?: string | null
  /**
   * GitHub #164: a reviewer stopped at a per-call cap (outcome 'capped'): the cap's key ('MaxTurns', 'MaxInputTokens',
   * 'MaxCostUsd', 'MaxMinutes'), its reason ('MaxTurns 100 reached') and the call's totals at the stop. Absent or null otherwise.
   */
  cap?: ReviewCallCapDto | null
  startedAt: string | null
  completedAt: string | null
  summary: string | null
  /** Warnings recorded separately by the executor. Legacy summaries remain literal text. */
  warnings?: string[] | null
  /** GH-61: a decision execution's structured output. Absent or null for other executions and older rows. */
  decision?: NodeDecisionDto | null
  /** GH-63: a Prompt execution's parsed output and per-call metadata. Absent or null for other kinds and rows with no output. */
  prompt?: NodePromptDto | null
  /** GitHub #117: an approval step's rationale and the facts behind it. Absent or null for other executions and older rows. */
  approval?: NodeApprovalDto | null
  /** GitHub #227: an approval or gate execution's reasons as data; absent for other executions and older rows. */
  reasonDetails?: GateReasonDto[] | null
  /**
   * GH-61: true when `summary` is only a preview of a longer stored summary; read the rest with
   * `getExecutionSummaryPage`. Not sent by the server yet (the payload cut is a later slice): absent means whole.
   */
  summaryTruncated?: boolean
  /**
   * GH-61: the stored summary's length in Unicode scalars (the paged read's offset unit) before the executor's
   * appended warning block. Paging stops here so the warnings, shown separately, are not shown twice.
   */
  summaryLength?: number | null
  /**
   * GitHub #172: a context-plan execution's plan: its mode, the shared budget and what was used, and the plan ledger (every file
   * with its decision, reason, tokens and the rule or model that chose it). Absent or null for other executions.
   */
  contextPlan?: ContextPlanDto | null
  /**
   * GitHub #201: a reviewer call's agent turns, tool calls and calls per tool (one-shot cli and api reviewers). Absent or null for
   * other executions and reviewers whose transport does not count them.
   */
  activity?: ReviewerActivityDto | null
}

/** GitHub #172: what the shared reviewer pack holds of one file besides the diff. */
export type ContextPlanDecision = 'Full' | 'Snippet' | 'Summary' | 'Skip'

/** GitHub #172: one plan ledger row. `by` is the rule (`rule:changed-production`, ...) or `model` that chose the decision. */
export interface ContextPlanEntryDto {
  path: string
  class: string
  role: string
  decision: ContextPlanDecision
  reason: string
  tokens: number
  by: string
  changed?: boolean
  units?: { id: string; name: string; startLine: number; endLine: number; tokens: number }[] | null
  checks?: string[] | null
}

/** GitHub #172: the context-plan node's output. */
export interface ContextPlanDto {
  mode: string
  budgetTokens: number
  sharedTokens: number
  planLedger: ContextPlanEntryDto[]
  chain?: string | null
  modelNote?: string | null
  modelAdjusted?: number
  historyCandidates?: number
  overBudget?: number
  /** GitHub #172 follow-up: how `budgetTokens` was sized; absent in plans stored before it. */
  budget?: ContextPlanBudgetDto | null
}

/**
 * GitHub #172 follow-up: the shared budget sized by the reviewer groups: `tokens` is RunTokenBudget over `expectedWrites` (the groups
 * expected to write the shared section to the prompt cache), at most SharedTokenBudget. `prefixHitRate` is earlier runs' cross-group
 * prefix hit, used only over `prefixHitSamples` of 3 or more.
 */
export interface ContextPlanBudgetDto {
  sharedTokenBudget: number
  runTokenBudget: number
  groups: number
  prefixHitRate?: number | null
  prefixHitSamples: number
  expectedWrites: number
  tokens: number
}

/** One page of a stored execution text: `nextOffset` (Unicode scalars) is null at the end. No total is sent. */
export interface ExecutionTextPageDto {
  text: string
  nextOffset: number | null
}

/** `pack`, or one reviewer attempt's `input` (its brief) or `output` (its answer). */
/** GitHub #171: `call-{callId}` is a model call's record; `-request` and `-response` its exact request and raw response. */
export type ExecutionArtifactPart =
  | 'pack'
  | 'input'
  | 'output'
  | 'transcript'
  | 'transcript-native'
  | `transcript-range-${string}`
  | `call-${string}`

export interface RetainedReviewTranscriptDto {
  part: ExecutionArtifactPart
  attempt: number
  taskId: string | null
  status: string | null
  capturedAt: string | null
  nativeConversationId: string | null
  truncated: boolean
}

export interface RetainedReviewTranscriptEventsDto {
  events: string[]
  nextOffset: number | null
}

/**
 * GitHub #147: `GET /api/review-runs/{id}/executions/{executionId}/trace?format=otlp`, one execution's retained
 * attempts and transcripts as an OTLP/JSON trace. `content` adds the redacted, capped text (off by default); `attempt`
 * (1 or more) and `part` (`transcript`, `transcript-native` or `transcript-range-{id}`) narrow it.
 */
export interface ExecutionTraceOptions {
  content: boolean
  attempt?: number
  part?: ExecutionArtifactPart
}

export interface ExecutionArtifactDto {
  part: ExecutionArtifactPart
  attempt: number | null
  taskId: string | null
  available: boolean
  /** Why the part is unavailable: a sentence, `expired` (retention removed the task) or `pending` (no answer yet). */
  reason: string | null
}

/** The raw parts an execution keeps. Only a reviewer (Agent) run through delegation keeps any. */
export interface ExecutionArtifactsDto {
  executionId: string
  kind: NodeKind
  items: ExecutionArtifactDto[]
}

/** The categorise blast radius, each on a 1-5 scale. */
export interface DecisionScoresDto {
  reach: number
  externalContract: number
  data: number
  rollbackAtRelease: number
  reversalAfterMonths: number
  exposure: number
}

export interface DecisionCheckDto {
  id: string
  title: string | null
  /** GitHub #67: where the check came from: seed, instance, repo, or "source <name>@<sha>" */
  layer?: string | null
  /** GitHub #119: the watched source the check was converted from, "<name>@<sha>" (with "; upstream moved to <sha>" while it has moved) */
  derivedFrom?: string | null
}

/** CARD-2180: one stored select candidate. A missing key stays absent, including a stored false or a probability of 0. */
export interface DecisionCandidateDto {
  id: string
  title?: string | null
  category?: string | null
  /** Stored enum name (`Major`, `Minor`), not a client enum. */
  severity?: string | null
  layer?: string | null
  derivedFrom?: string | null
  probability?: number | null
  selected?: boolean | null
  shadow?: boolean | null
  shadowSelected?: boolean | null
  reason?: string | null
}

/** Categorise fills changeKind, scores and categories; select fills selectedChecks. */
export interface NodeDecisionDto {
  changeKind: string | null
  scores: DecisionScoresDto | null
  categories: string[] | null
  selectedChecks: DecisionCheckDto[] | null
  /** CARD-2180: selected, shadow-selected, then at most 32 rejected. Absent on older rows. */
  candidates?: DecisionCandidateDto[] | null
  /** CARD-2180: rejected candidates left off this list. Absent when `candidates` itself is absent; 0 when none were dropped. */
  candidatesOmitted?: number | null
  answers?: DecisionAnswerTrace[] | null
  /** GitHub #128: every chain call a Decision or Completion execution stored (bounded); absent or null for older rows. */
  calls?: DecisionCallTrace[] | null
  /** GitHub #128: calls left out by the stored-call cap. */
  callsOmitted?: number
}

/** GitHub #128: one decision- or completion-chain call. `questions` is capped; `questionCount` is the full count. */
export interface DecisionCallTrace {
  chain: string
  entry: number
  provider: string
  transport: string
  model?: string | null
  outcome: string
  questions: string[]
  questionCount: number
  inputTokens: number
  outputTokens: number
  costUsd: number
  costBasis: string
  latencyMs: number
  startedAt?: string | null
  /** GitHub #151: why the chain did not use this call's answer (the step's response check rejected it); absent otherwise. */
  reason?: string | null
  /** GitHub #169: a failed call's HTTP status; absent for calls with no HTTP error and older rows. */
  httpStatus?: number | null
  /** GitHub #169: a failed call's enumerated reason (`max_tokens_exceeded`, `invalid_api_key`, ..., `unknown`). */
  errorReason?: string | null
  /** GitHub #169: the execution's artifact attempt that kept this call's request and response. */
  artifactAttempt?: number | null
  artifactParts?: string[] | null
  /** GitHub #171: the id Antiphon gave the call (its record parts, and the `x-litellm-call-id` sent to the proxy). */
  callId?: string | null
  /** GitHub #171: the provider's or proxy's own id for the call. */
  providerCallId?: string | null
  /** GitHub #171: the cached shares of the input and the thinking share of the output. */
  cacheReadTokens?: number | null
  cacheWriteTokens?: number | null
  thinkingTokens?: number | null
}

export interface DecisionAnswerTrace {
  question: string
  value?: string | null
  confidence?: number | null
  probabilities?: Record<string, number> | null
  refused: boolean
  provider?: string | null
  model?: string | null
  threshold?: number | null
  escalated: boolean
  escalations: {
    fromProvider: string
    toProvider: string
    confidence?: number | null
    /** Null for a completion step's fallback (GitHub #151), which has no confidence threshold. */
    threshold?: number | null
    /** GitHub #151: why the earlier entry's answer was not used; absent for a confidence escalation. */
    reason?: string | null
  }[]
  /** GitHub #156: every sample of a multi-sample question and how they were aggregated; absent for a single answer. */
  sampling?: DecisionSamplingDto | null
  /** GitHub #156 follow-up: the answer's distance from its gate's cut-off; absent for a question that drives no gate. */
  margin?: DecisionGateMarginDto | null
}

/**
 * GitHub #156 follow-up: how far an answer is from the cut-off of the human-approval rule it drives (`gate`), whether that is
 * within the configured `CutoffMargin` (uncertain) and, for an uncertain answer, where it went.
 */
export interface DecisionGateMarginDto {
  gate: string
  probability: number
  cutoff: number
  distance: number
  margin?: number | null
  uncertain: boolean
  route?: string | null
  outcome?: string | null
}

/** GitHub #156: one sample (0 is the chain's own answer) and the 1-5 score it reads as (absent for a choice). */
export interface DecisionSampleDto {
  sample: number
  value?: string | null
  score?: number | null
  confidence?: number | null
  probabilities?: Record<string, number> | null
  refused: boolean
  provider?: string | null
  model?: string | null
}

/** GitHub #156: the aggregate, the samples, whether they disagreed (a flip), their spread and the variance threshold. */
export interface DecisionSamplingDto {
  aggregate: string
  samples: DecisionSampleDto[]
  aggregateValue?: string | null
  flipped: boolean
  spread: number
  varianceThreshold?: number | null
  highVariance: boolean
  /** GitHub #156 follow-up: the samples came from the first answering entry, without its confidence escalation. */
  firstEntry?: boolean | null
  /** GitHub #156 follow-up: where a high-variance answer went (`next-entry`, `human`, `chain:<name>`). */
  route?: string | null
  /** GitHub #156 follow-up: what that route did, or why the aggregate stands. */
  routeOutcome?: string | null
}

/** One completion-chain call a Prompt execution made: which entry, its outcome code and its spend. */
export interface PromptAttemptDto {
  provider: string
  outcome: string
  model: string | null
  inputTokens: number
  outputTokens: number
  costUsd: number
  costBasis: string
  latencyMs: number
}

/**
 * GitHub #117: why an approval step needed no person, in business terms (`rationale`, null when no template is configured
 * or a person is needed), and the facts it read, each with its values and the source that answered (`path`,
 * `change-ticket`, `static` or an extension). `factNotes` names a facts source that failed.
 */
export interface NodeApprovalDto {
  rationale: string | null
  facts: NodeFactDto[] | null
  factNotes: string[] | null
  /** CARD-2180: the stored verdict. Absent when the row did not store `required`, including a bot approval. */
  required?: boolean | null
  reasons?: string[] | null
  notChecked?: string[] | null
  policySource?: string | null
}

export interface NodeFactDto {
  key: string
  values: string[]
  source: string
}

/**
 * GH-63: what a Prompt execution stored. `fields` are the accepted schema values in ordinal key order (null after a
 * failure); `failureReason` is set for a failed or failed-continued run. Raw prompts and responses are never stored.
 */
export interface NodePromptDto {
  fields: { key: string; value: string }[] | null
  attempts: PromptAttemptDto[]
  failureReason: string | null
}

export interface GatePassDto {
  login: string
  reason: string
  at: string
}

export interface ReviewGateDto {
  id: string
  runId: string
  kind: GateKind
  status: QueueItemStatus
  teamKey: string | null
  assigneeLogin: string | null
  assigneeDisplayName: string | null
  openedAt: string
  decidedAt: string | null
  decidedBy: string | null
  decision: GateDecision | null
  steerPrompt: string | null
  /** why a human is needed */
  reasons: string[]
  /** GitHub #227: `reasons` as data, with each check reason's id, title and severity. */
  reasonDetails?: GateReasonDto[]
  allowedDecisions: GateDecision[]
  /** computed by the server for the current viewer (`GET /api/review-me`) */
  viewerCanDecide: boolean
  /** e.g. 'You are the author'; null when the viewer can decide */
  viewerCannotDecideReason: string | null
  /** "not me" passes, oldest first; passers are excluded from the next random pick */
  passes: GatePassDto[]
  /** GitHub #133: decidedBy decided through a BYOA key ("via BYOA") */
  decidedViaByoa?: boolean
  /** GitHub #334: a person's approval on the code host the gate saw, and what it did; null when none */
  hostApproval?: ReviewHostApprovalNote | null
  /** GitHub #371: whether a person's approval of an earlier head still counts here, and why; null when that was not in question */
  earlierApproval?: ReviewEarlierApprovalNote | null
  /** GitHub #370: the viewer may take this approval back now; only on a run's own page */
  canUndo?: boolean
  undoneAt?: string | null
  undoneBy?: string | null
}

/** GitHub #371: what became of a person's approval after a push. A kept one goes on naming the head the person looked at. */
export interface ReviewEarlierApprovalNote {
  login: string
  approvedHead: string
  action: 'kept' | 'withdrawn'
  /** Changed lines since that head; null when they could not be counted */
  lines: number | null
  limit: number
  why: string
}

/** GitHub #334: an approval on the code host seen at a gate. */
export interface ReviewHostApprovalNote {
  login: string
  reviewId: string | null
  /** the head the review approved */
  commitSha: string | null
  submittedAt: string
  /** approved / carried: it decided the gate; flagged / older: shown only */
  action: 'approved' | 'carried' | 'flagged' | 'older'
  /** the head the gate is for */
  reviewedHead: string
  commitsSince: number | null
  seenAt: string
  dismissedAt?: string | null
}

export interface ReviewIterationDto {
  iteration: number
  round: number
  trigger: ReviewIterationTrigger
  startedAt: string
  /** what this iteration reviewed (null until intake pins it); the next delta starts from headSha */
  baseSha: string | null
  headSha: string | null
}

/** GitHub #374: a line of "What it does", written by a model, and what it was read from. */
export interface ReviewRunAboutLineDto { text: string; source: { label: string; url: string } }

export interface ReviewRunAboutDto {
  headSha: string | null
  /** The deck is of the head the run reviews now */
  current: boolean
  lines: ReviewRunAboutLineDto[]
}

export interface ReviewRunDetailDto extends ReviewRunSummaryDto {
  /** GitHub #373: the median time of the repository's last rounds; only while a round runs */
  usualRoundSeconds?: number | null
  /** GitHub #371: an approval also covers later pushes that change at most this many lines; null when the rule is off */
  smallPushLines?: number | null
  /** GitHub #373: a person stopped the last round; the run waits for a push or a requested round */
  stoppedRound?: { round: number; by: string; at: string; reason: string | null } | null
  categories: string[]
  workflowRevisionId: string | null
  /** GH-62 S4: a revision saved for this run's next round, pinned when that round starts */
  pendingWorkflowRevisionId?: string | null
  iterations: ReviewIterationDto[]
  /** every execution across iterations */
  nodes: NodeExecutionDto[]
  gates: ReviewGateDto[]
  /** GitHub #88: what a dry run would have sent, in order */
  dryRunWrites?: DryRunWriteDto[]
  /** GitHub #64: findings imported from other reviewers' PR threads */
  foundByOthers?: number
  /** GitHub #118: what the run's cached model calls cost when first made (saved, not in costUsd) */
  cacheSavedUsd?: number
  /**
   * GitHub #174-#177: the layer bundles the run read, with (GitHub #177) one hash per kind and the config hash; null when no layer
   * bundle is configured.
   */
  configBundles?: ReviewConfigBundleStampDto | null
  /** GitHub #178: SHA-256 of the workflow graph the run started on */
  workflowHash?: string | null
  /** GitHub #178: SHA-256 of the effective policy stamped on the run */
  policyHash?: string | null
  /**
   * GitHub #201: the reviewer calls' agent turns and tool calls (the ShowCost footer's numbers): totals, calls per tool and each
   * call with its reads, cap and whether it is called out. Absent or null when no reviewer call counted them.
   */
  reviewerActivity?: ReviewReviewerActivityDto | null
  /**
   * GitHub #233: the ShowCost footer's layout for the run page, whatever ShowCost is: the headline, one Markdown list item per round
   * (newest first) and the run totals, as the PR bodies show them, with no round left out.
   */
  costFooter?: ReviewCostFooterDto | null
  /**
   * GitHub #172 follow-up: each iteration's context metrics from its collate (the context plan's shared section over the groups,
   * the packs' tokens, the reviewers' prompt-cache reads and writes and prefix hit, their reads and the reads the plan avoided),
   * for every run whoever started it. Empty or absent when no collate recorded them.
   */
  contextMetrics?: ReviewContextMetricsDto[]
  /**
   * GitHub #295: the latest iteration's diff coverage (changed files whole in a reviewer's pack, outlined, hunk headers only, opened,
   * seen by none). GitHub #327: with each reviewer group's coverage, the shared diff's budget and the complete list of production files
   * no reviewer saw. Null or absent when no collate measured one.
   */
  diffCoverage?: ReviewDiffCoverageDto | null
  /**
   * GitHub #210: what the shadow checks' reviewers found, per iteration, apart from the run's findings: never posted and never
   * counted toward approval, blocking or a gate. Empty or absent when no shadow check was reviewed.
   */
  shadowFindings?: ReviewShadowFindingDto[]
  /** GitHub #210: each shadow check's status row from its reviewer (`pass`, `finding`, `n/a`, `unverified`), per iteration. */
  shadowChecks?: ReviewShadowCheckDto[]
}

/** GitHub #210: one finding of a shadow check, as its reviewer reported it; never posted or counted. */
export interface ReviewShadowFindingDto {
  iteration: number
  group: string
  checkId: string
  severity: string
  confidence: number
  filePath: string
  /** the anchor's line at the reviewed head; null when the anchor was not found (see note) */
  line: number | null
  inDiff: boolean
  anchor: string
  title: string
  body: string
  suggestion: string | null
  note: string | null
}

/** GitHub #210: a shadow check's status row from its reviewer in one iteration. */
export interface ReviewShadowCheckDto {
  iteration: number
  group: string
  checkId: string
  status: 'pass' | 'finding' | 'n/a' | 'unverified' | (string & {})
  detail: string | null
}

/** GitHub #327: what one reviewer group saw of the changed files; tokens at four characters a token. */
export interface ReviewGroupCoverageDto {
  groupKey: string
  /** Changed files whole in its pack: the shared diff's and its own share's. */
  whole: number
  opened: number
  /** The files left out of the shared diff that its checks point at, and those it neither had whole nor opened. */
  relevant: number
  relevantUnseen: number
  unseenPaths: string[]
  packTokens: number
  shardTokens: number
}

/** GitHub #295: one capped step's files not checked, with the policy key that sets its cap. */
export interface ReviewCoverageSkipDto {
  step: string
  capKey: string
  files: number
  cap: number
  paths: string[]
}

/** GitHub #295 / #327: what the reviewers saw of one iteration's changed files. */
export interface ReviewDiffCoverageDto {
  iteration: number
  changed: number
  whole: number
  headersOnly: number
  opened: number
  unseen: number
  productionUnseen: number
  /** The production files no reviewer saw, in changed-file order (complete since GitHub #327; the first 50 before). */
  unseenProduction: string[]
  outlined?: number
  groups?: ReviewGroupCoverageDto[]
  diffBudgetTokens?: number | null
  diffTokens?: number | null
  /** The pack tier the change fell in (its MinChangedTokens), and the change's size; null when no tier applied. */
  packTier?: number | null
  changedTokens?: number | null
  skipped: ReviewCoverageSkipDto[]
  noDiffText: number
  noDiffTextPaths: string[]
  diffSource?: string | null
  findingsWithoutDiff: number
  partial: boolean
}

/** GitHub #172 follow-up: one iteration's context metrics; token counts at four characters a token. */
export interface ReviewContextMetricsDto {
  iteration: number
  /** `rules`, `model`, or `off` when no plan ran. */
  planMode: string
  groups: number
  packTokens: number
  sharedPlanTokens: number
  extraPlanTokens: number
  cacheReadTokens: number
  cacheWriteTokens: number
  prefixTokens?: number | null
  prefixHitTokens?: number | null
  readsRecorded: boolean
  reads: number
  heldReads: number
  missedReads: number
  openedSkipped: number
  /** Per group, the files the plan held that it did not open (at most the reads it saved). */
  readsAvoided: number
}

/**
 * GitHub #233: the cost footer's parts. `rounds` holds one Markdown list item per round, newest first (a called-out reviewer call is an
 * indented sub-item); `earlierRounds` says how many older rounds a posted footer left out; `totals` is the last item.
 */
export interface ReviewCostFooterDto {
  headline: string
  rounds: string[]
  earlierRounds?: string | null
  totals: string
}

/** GitHub #201: a run's reviewer calls; `turnsWarnAt` is the effective Review:Policy:CostTurnsWarnAt. */
export interface ReviewReviewerActivityDto {
  calls: number
  turns: number
  toolCalls: number
  /** calls per tool, most used first */
  tools: Record<string, number>
  turnsWarnAt: number
  reviewers: ReviewReviewerCallDto[]
}

/** GitHub #201: one reviewer call. fileReads / readsOutsidePack are null when the context ledger knows nothing. */
export interface ReviewReviewerCallDto {
  executionId: string
  group: string
  iteration: number
  turns: number
  toolCalls: number
  tools: Record<string, number>
  fileReads?: number | null
  readsOutsidePack?: number | null
  filesOutsidePack?: number | null
  cap?: ReviewCallCapDto | null
  /** capped, or at or over turnsWarnAt turns */
  flagged: boolean
  /** the call's transcript page (GitHub #199) */
  transcriptUrl: string
}

/** GitHub #201: a reviewer call's agent turns, tool calls and calls per tool, summed over its attempts. */
export interface ReviewerActivityDto {
  turns: number
  toolCalls: number
  tools?: Record<string, number> | null
}

/** GitHub #174-#177: the run's layer stamp, as far as the run page reads it. */
export interface ReviewConfigBundleStampDto {
  team?: string | null
  configHash?: string | null
  kinds?: Record<string, string> | null
  drift?: string[] | null
}

/**
 * GitHub #363: why an event's code-host sync did not complete. `operation` 'reply': the reply did not
 * post; 'resolve': the reply posted but the thread was not resolved; null: a note only (e.g. the thread
 * was resolved on the code host by a person). `kind` is a CodeHostFailureKind name (`Rejected`,
 * `NotFound`, `InvalidRequest`, `Unavailable`, `RateLimited`, ...) or `NoAccess` (the resolve was skipped
 * because the reviewer account has read access; the event is Synced). `nextAttemptAt` is set while a
 * failed attempt is retried with backoff.
 */
export interface ReviewSyncIssueDto {
  operation: 'reply' | 'resolve' | null
  kind: string | null
  message: string | null
  attempts: number
  attemptedAt: string | null
  nextAttemptAt: string | null
}

/** GitHub #363: what a sync retry did: Failed events set back to Pending, and events the sync pass then handled. */
export interface ReviewSyncRetryResultDto {
  reset: number
  handled: number
}

export interface FindingEventDto {
  id: string
  action: FindingAction
  actorLogin: string
  actorDisplayName: string | null
  reasonCategory: ReasonCategory | null
  scope: DismissScope | null
  text: string | null
  syncState: SyncState
  /** GitHub #363: why this event's sync failed or was skipped, or null */
  syncIssue?: ReviewSyncIssueDto | null
  createdAt: string
  /** GitHub #133: the actor responded through a BYOA key ("via BYOA") */
  viaByoa?: boolean
  /** GitHub #190: an imported reply's classification, or a person's correction of it */
  intent?: ReplyIntentDto | null
}

/** GitHub #190: what a reply on a finding's thread means. */
export type ReplyIntentOutcome =
  /** Rows from before GitHub #382, when a fix and a promise were one outcome. */
  | 'FixedOrWillFix'
  /** GitHub #382: fixed, and the reply names a commit of the PR that changes the finding's file. */
  | 'Fixed'
  /** GitHub #382: says it is fixed and nothing backs it yet; the next fix check decides. */
  | 'FixClaimed'
  /** GitHub #384: part is fixed, part is not. */
  | 'PartlyFixed'
  /** GitHub #382: a fix is promised, not done. */
  | 'WillFix'
  /** GitHub #382: asks someone to make the change. */
  | 'Requested'
  | 'Accepted'
  /** GitHub #254: agreed, and the work moves to a ticket or a follow-up. */
  | 'Deferred'
  | 'FalsePositive'
  | 'ByDesign'
  | 'WrongDirection'
  | 'StandingInstruction'
  | 'Question'
  | 'Other'

/** GitHub #190: where an instruction taken from a reply applies. */
export type InstructionScope = 'PullRequest' | 'Path' | 'Repo' | 'Team'

/** GitHub #388: one model's reading of a reply: the outcome's name as it was offered (`will_fix`, or one the policy named) and its score. */
export interface ReplyReadingDto {
  outcome: string
  intent: ReplyIntentOutcome
  confidence?: number | null
  provider?: string | null
  model?: string | null
}

/** GitHub #388: the first reading held against the bar, and the judge's when the first was under it. */
export interface ReplyJudgementDto {
  /** the score the first reading needed */
  bar?: number | null
  first: ReplyReadingDto
  /** under the bar, so the judge was asked */
  escalated: boolean
  /** null when it was not asked or gave no answer */
  judge?: ReplyReadingDto | null
  decidedBy: 'first' | 'judge'
  /** why the first reading had no score to compare, or the judge gave no answer */
  reason?: string | null
}

/** GitHub #190: a reply's classification; `classifier` is `model`, `regex`, `regex-fallback` or `user` (a correction). */
export interface ReplyIntentDto {
  outcome: ReplyIntentOutcome
  standingInstruction: boolean
  /** the model's confidence; null for the regexes and a correction */
  confidence: number | null
  instruction: string | null
  scope: InstructionScope | null
  /** the glob of a `Path` scope */
  scopePath: string | null
  classifier: string
  /** the classifier's own reading, when a person corrected it */
  classified?: ReplyIntentDto | null
  /** GitHub #382: what the classifier answered, when a rule recorded something else as `outcome` */
  pick?: ReplyIntentOutcome | null
  /** GitHub #382: why the rule changed the reading, or the commit that backs a fix */
  note?: string | null
  /** GitHub #388: the outcome's name in the policy's own list; absent for the built-in list */
  option?: string | null
  /** GitHub #388: the hash of that list */
  optionSet?: string | null
  /** GitHub #388: both readings, when a bar applied */
  judgement?: ReplyJudgementDto | null
  correctedBy?: string | null
  correctedAt?: string | null
}

/** GitHub #190: `POST /api/review-findings/{id}/events/{eventId}/intent`. */
export interface ReplyIntentCorrectionRequest {
  outcome: ReplyIntentOutcome
  standingInstruction?: boolean
  instruction?: string | null
  scope?: InstructionScope | null
  scopePath?: string | null
}

export interface ReviewVerification {
  facts: number | null
  worth: number | null
  factsReason: string | null
  worthReason: string | null
}

/** GitHub #155: which score the round's posting bar compared. */
export type ReviewPlacedBy = 'reviewer' | 'facts'

/** GitHub #155/#167: where publish placed a finding; `notPosted` when publish has not placed it. */
export type ReviewPlacement = 'inline' | 'summary' | 'belowBar' | 'notPosted'

/** GitHub #167: the posting bar of the round a finding was placed in, and the score compared with it. */
export interface ReviewRoundBarDto {
  round: number
  /** the rounds.post row that applied */
  row: number
  minSeverity: string
  minConfidence: number
  placementScore: string
  nitsInline: boolean
  maxNits: number | null
  score: number
  scoredBy: ReviewPlacedBy
}

/** GitHub #335: one reaction on a finding's comment. `meaning` follows Review:Policy:Reactions. */
export interface ReviewFindingReactionDto {
  login: string
  /** GitHub's REST name: +1, -1, laugh, hooray, confused, heart, rocket, eyes */
  content: string
  meaning: 'positive' | 'negative' | 'ignored'
  reactedAt: string
}

/** GitHub #335: people's reactions on the finding's comment, as the last sync read them. */
export interface ReviewFindingReactionsDto {
  positive: number
  negative: number
  items: ReviewFindingReactionDto[]
}

export interface ReviewFindingDto {
  /** GitHub #372: whether the PR's author may settle this dispute themselves; absent when it is not disputed */
  authorMaySettle?: boolean | null
  /** GitHub #375: what goes wrong for people; absent when the finding has one text, `body` */
  harm?: string | null
  /** GitHub #375: the rest of `body`, what is wrong in the code; only with `harm` */
  fault?: string | null
  /** GitHub #335: null until a reaction was seen */
  reactions?: ReviewFindingReactionsDto | null
  verification?: ReviewVerification | null
  /** GitHub #155: the verifier's facts score as stored on the finding */
  verifierFacts?: number | null
  /** GitHub #155: which score decided placement; absent for findings placed before it was recorded */
  placedBy?: ReviewPlacedBy | null
  placement?: ReviewPlacement | null
  /** It holds the bot's approval now, by the server's own rule. Absent on the result of a reply. */
  blocksMerge?: boolean | null
  /** GitHub #167: why publish placed it there */
  placementReason?: string | null
  /** GitHub #167: the round's posting bar applied */
  roundBar?: ReviewRoundBarDto | null
  /** GitHub #320: the latest fix-check verdict and a person's answer to it; absent when no fix check judged the finding */
  fixCheck?: ReviewFindingFixCheckDto | null
  /** GitHub #383: a fix asked for on the thread that has not arrived; `from` is null when the reply names nobody */
  fixRequest?: { by: string; from: string | null; at: string } | null
  /** GitHub #384: open, and part of it is fixed; `remaining` is what a reply says is left */
  partlyFixed?: boolean
  remaining?: string | null
  id: string
  runId: string
  /** F1 */
  key: string
  checkId: string | null
  /** the check's @humans text */
  checkWhy: string | null
  severity: Severity
  /** 'security', 'data-loss' */
  flags: string[]
  bypassesRoundBar: boolean
  confidence: number
  filePath: string
  lineStart: number | null
  lineEnd: number | null
  anchor: string
  title: string
  body: string
  suggestion: string | null
  /** unified-diff hunk around the anchor at the reviewed head */
  hunk: string | null
  status: FindingStatus
  roundRaised: number
  posted: boolean
  syncState: SyncState
  /** GitHub #363: the latest event's issue with a non-null operation (a failure or a NoAccess skip), or null */
  syncIssue?: ReviewSyncIssueDto | null
  externalThreadUrl: string | null
  events: FindingEventDto[]
}

/** GitHub #115/#320: a fix-check verdict. `unverified` was judged below the bar (or not answered); `untouched` had no change to judge. */
export type FixVerdict = 'fixed' | 'partly' | 'not-fixed' | 'outdated' | 'unverified' | 'untouched' | 'exempted'

/**
 * GitHub #320: a finding's latest fix-check verdict. `leaning` is the way an unverified answer leaned and `confidence` its probability,
 * against the run's `threshold`. `decision` is a person's Confirm fixed (`fixed`) or Still present (`present`) after it; `canDecide`
 * says the verdict is unconfirmed and still open to that answer.
 */
export interface ReviewFindingFixCheckDto {
  verdict: FixVerdict
  leaning: Exclude<FixVerdict, 'unverified' | 'untouched'> | null
  confidence: number | null
  threshold: number
  commit: string | null
  /** `path:line` */
  citation: string | null
  head: string
  /** what the check said on the PR, when it said anything */
  detail: string | null
  /** a short excerpt of the evidence: the hunk with the flagged line, or the head lines around it */
  excerpt: string | null
  checkedAt: string
  decision?: 'fixed' | 'present' | null
  decidedBy?: string | null
  decidedAt?: string | null
  canDecide?: boolean
}

/** GitHub #320: what `POST /api/review-runs/{id}/fix-check` returns. */
export interface FixCheckReportDto {
  method: string
  note: string | null
  since: string
  head: string
  verdicts: { key: string; verdict: FixVerdict; confidence: number | null; leaning?: string | null; detail?: string | null }[]
}

/** GitHub #274: what kind of file a lookup named: held by the pack, a changed file whose diff it did not hold, or an unchanged file. */
export type ContextLookupKind = 'held' | 'changed' | 'unchanged'

/** GitHub #274: one reviewer call: a Read (with its line range when partial), a Grep (pattern, filter, result files) or a Glob. */
export interface ContextLookupDto {
  part: number
  turn: number
  sequence: number
  tool: 'read' | 'grep' | 'glob' | string
  path: string | null
  searchPath: string | null
  pattern: string | null
  glob: string | null
  lineStart: number | null
  lineEnd: number | null
  files: string[]
  kind: ContextLookupKind | null
  /** False only for a file the pack held. */
  outsidePack: boolean
  /** The other groups of the iteration that made the same lookup. */
  alsoBy: string[]
}

/** GitHub #275: a file prefetched for a reviewer group, and whether the group used it (opened it, or cited it in a finding). */
export interface ContextPrefetchDto {
  path: string
  /** `group` (its tail) or `shared` (the shared section) */
  placement: string
  decision: string
  /** `rule` or `model` */
  by: string
  tokens: number
  reason: string
  opened: boolean
  cited: boolean
  used: boolean
}

export interface ContextGroupDto {
  group: string
  lookups: number
  outsidePack: number
  turns: number
  items: ContextLookupDto[]
  /** GitHub #275 */
  prefetched?: ContextPrefetchDto[]
}

export interface ContextRepeatDto {
  tool: string
  path: string | null
  searchPath: string | null
  pattern: string | null
  glob: string | null
  kind: ContextLookupKind | null
  groups: string[]
  calls: number
}

/** GitHub #274: `GET /api/review-runs/{id}/context-reads`. */
export interface ContextLookupsDto {
  runId: string
  summary: {
    lookups: number
    reads: number
    heldReads: number
    changedReads: number
    unchangedReads: number
    greps: number
    globs: number
    repeated: number
    /** GitHub #275: group and file pairs prefetched, and of them those used */
    prefetched?: number
    prefetchUsed?: number
  }
  iterations: { iteration: number; groups: ContextGroupDto[]; repeats: ContextRepeatDto[] }[]
}

/** A candidate dropped before publishing (GitHub #79): by collate (duplicate, anchor not found) or the verifier. */
export interface DroppedFindingDto {
  verification?: ReviewVerification | null
  iteration: number
  stage: 'collate' | 'verify' | (string & {})
  group: string
  checkId: string
  filePath: string
  line: number | null
  anchor: string
  title: string | null
  severity: string | null
  confidence: number | null
  /** the verifier's probability that the finding holds; null unless disproved */
  verifierProbability: number | null
  reason: string
}

export interface FindingResponseRequest {
  action: FindingAction
  reasonCategory?: ReasonCategory
  scope?: DismissScope
  text?: string
}

export type RunFindingResponse = FindingResponseRequest & { findingId: string }

export interface GateDecisionRequest {
  decision: GateDecision
  steerPrompt?: string
  /** GitHub #336: a disputed findings gate only: a decision per listed finding by key; `decision` covers the rest. */
  findings?: Record<string, GateDecision>
}

/** GitHub #288: `POST /api/review-gates/{id}/nudge`: who the author's nudge went to and the chat destinations it reached. */
export interface ReviewNudgeResultDto {
  gateId: string
  to: string
  sentTo: string[]
  at: string
  nextAt: string
  text: string
}

export interface QueueItemDto {
  gate: ReviewGateDto
  run: ReviewRunSummaryDto
  ageWorkingMinutes: number
  slaWorkingMinutes: number
  slaState: SlaState
}

export interface ReviewViewerDto {
  login: string
  displayName: string | null
  teams: string[]
  /** GH-62 D-5: false when `Review:WorkflowEditors` (or a repository-only sign-in) keeps this viewer off instance-wide saves */
  maySaveInstanceWorkflow?: boolean
  /** GitHub #97: the identity before mapping to the code-host login, and the step that produced it */
  identity?: string | null
  loginSource?: 'user' | 'code-host sign-in' | 'override' | 'resolver' | 'rule' | 'identity' | 'byoa key' | (string & {}) | null
  /** GitHub #96: the e-mail a trusted proxy sent */
  email?: string | null
  /**
   * GitHub #124: `Review:Trace:ViewerUrl`, the external trace viewer (Phoenix, Langfuse) as a URL template whose
   * `{traceId}` placeholder the Trace tab fills; absent or null when none is configured.
   */
  traceViewerUrl?: string | null
}

/** One saved code-host login on `GET` and `PUT /api/me/identities`. */
export interface ReviewViewerIdentityItemDto {
  host: string
  login: string
  updatedAt: string
}

/** The signed-in viewer's own saved logins. `canEdit` is false for GitHub sign-in and a BYOA key. */
export interface ReviewViewerIdentitiesDto {
  identity: string
  canEdit: boolean
  items: ReviewViewerIdentityItemDto[]
}

/** `PUT /api/me/identities`. A null or empty `login` clears the row. An omitted `host` is the default host. */
export interface ReviewViewerIdentityUpdate {
  host?: string | null
  login?: string | null
  /**
   * CARD-2933 review: the identity the editor showed, required for saving and clearing (400 identity_required when missing
   * or blank); the server refuses (409 identity_changed) when another person is signed in.
   */
  identity: string
}

export interface ModelUsageDto {
  model: string
  provider: string
  transport: Transport
  calls: number
  costUsd: number
}

export interface ReviewKpisDto {
  inReview: number
  waitingOnHumans: number
  averageRounds: number
  costTodayUsd: number
  costPerAcceptedFindingUsd: number | null
  modelUsage: ModelUsageDto[]
}

export interface WorkflowSectionDto {
  id: string
  title: string
  nodeIds: string[]
  /** default display state; the viewer's own toggles win */
  collapsed: boolean
}

export interface WorkflowNodeDto {
  id: string
  kind: NodeKind
  run: string | null
  description: string | null
  params: Record<string, unknown>
}

export interface WorkflowEdgeDto {
  from: string
  to: string
  label: string | null
  maxIterations: number | null
  isBackEdge: boolean
  /** The gate that opens when maxIterations is exceeded (design D-2); required on limited back edges. */
  overflow?: string | null
  description?: string | null
}

export interface WorkflowGraphDto {
  name: string
  revisionId: string | null
  hash: string
  sections: WorkflowSectionDto[]
  nodes: WorkflowNodeDto[]
  edges: WorkflowEdgeDto[]
}

export interface WorkflowDiagnosticDto {
  severity: DiagnosticSeverity
  code: string
  message: string
  nodeIds: string[]
  edge: { from: string; to: string; index?: number } | null
  /** The node parameter the diagnostic is about, when the validator names one (for example `prompt` or `timeout`). */
  field?: string | null
}

export interface WorkflowValidationDto {
  valid: boolean
  diagnostics: WorkflowDiagnosticDto[]
}

/** Where a saved workflow revision applies to fresh intake (GH-62 S2); a repository wins over the instance. */
export type WorkflowScope = 'Instance' | 'Repository' | 'NextRound'

/** Server limits for a saved revision (`ReviewWorkflowEditorService`). */
export const WORKFLOW_REVISION_NAME_MAX = 200
export const WORKFLOW_REVISION_NOTE_MAX = 2000

export interface SaveWorkflowRevisionRequest {
  scope: WorkflowScope
  /** required for `Repository`, refused for `Instance` */
  repositoryKey?: string
  name: string
  note: string
  graph: WorkflowGraphDto
  /** the newest saved revision at the scope when editing began, `EMPTY_REVISION_ID` for none; 409 `workflow_save_conflict` once stale */
  baseRevisionId?: string
  /** GH-62 S4: the run a `NextRound` save is for */
  runId?: string
  /** save even though the base is stale */
  force?: boolean
}

/** `baseRevisionId` when the scope had no saved revision. */
export const EMPTY_REVISION_ID = '00000000-0000-0000-0000-000000000000'

/** A saved revision's metadata; its graph is `getWorkflowRevision(id)`. */
export interface WorkflowRevisionSummaryDto {
  id: string
  hash: string
  name: string
  scope: WorkflowScope | null
  repositoryKey: string | null
  note: string | null
  authorLogin: string | null
  createdAt: string
}

/** One registered step of `GET /api/review-workflows/steps` (GH-62 S3 D-6). */
export interface WorkflowStepDto {
  run: string
  kind: NodeKind
  /** the contract outcomes a route may be labelled with */
  outputs: string[]
  chain: { family: string; default: string } | null
  acceptsInputs: boolean
  requiredSteps: string[]
}

/** The server's step registry: what the draft editor may add, plus the Gate decisions and Wait events. */
export interface WorkflowStepCatalogueDto {
  steps: WorkflowStepDto[]
  gateDecisions: string[]
  waitEvents: string[]
}

/** The 422 body of a refused save: the server-side validation; nothing was stored. */
export interface WorkflowSaveRefusalDto {
  error: 'workflow_invalid'
  validation: WorkflowValidationDto
}

export type WorkflowPolicySource = 'InstanceOverride' | 'RepoRule' | 'WorkflowRevision' | 'StepDefault'

export interface WorkflowPolicyValue<T> {
  value: T
  source: WorkflowPolicySource
}

export interface WorkflowNodePolicyDto {
  nodeId: string
  onFailure: WorkflowPolicyValue<'stop' | 'continue'> | null
  gatesOff: WorkflowPolicyValue<boolean> | null
  chain: WorkflowPolicyValue<string> | null
}

export interface WorkflowPolicyDto {
  runId: string
  revisionId: string | null
  name: string
  hash: string
  nodes: WorkflowNodePolicyDto[]
}

export interface ListResult<T> {
  items: T[]
  total: number
}

/**
 * GitHub #116: `GET /api/review-runs`. `finished` counts the finished runs that match the other filters; with
 * `activeOnly` they are left out of `items` and `finishedHidden` is that count. Optional: an older server omits them.
 */
export interface ReviewRunListResult extends ListResult<ReviewRunSummaryDto> {
  activeOnly?: boolean
  finished?: number
  finishedHidden?: number
  /** `Review:RunsList:FailedActiveDays`: a failed run stays active this many days after its last update */
  failedActiveDays?: number
}

export interface ReviewRunFilter {
  status?: ReviewRunStatus
  /** GitHub #116: any of these statuses; sent as one comma-separated `status` */
  statuses?: ReviewRunStatus[]
  /** GitHub #116: leave finished runs out (server-side, `active=true`) */
  active?: boolean
  repo?: string
  stage?: ReviewStage
  q?: string
  /** GitHub #90: only runs with an open gate of this kind */
  gate?: GateKind
  /** GitHub #165: only the case runs of this eval, suite, case or variant */
  eval?: string
  suite?: string
  evalCase?: string
  variant?: string
}

export interface CreateReviewRunRequest {
  host: ReviewHost
  repo: string
  prNumber?: number
  baseSha?: string
  headSha?: string
  title?: string
  /** GitHub #88: run every step but send nothing to the code host */
  dryRun?: boolean
  /** GitHub #118: how this run uses an active model-call cache */
  modelCache?: ModelCacheDirective
  /** GitHub #157: a Review:Credentials:Profiles name allowed for the repo; its key pays for the run's model calls */
  credentialProfile?: string
  /**
   * GitHub #209: start a run although a run of the same repo, PR and head is open or finished with a posted outcome (or, for a dry
   * run, an earlier dry run on that head exists). Without it the server answers 409 `review_run_exists_for_head` naming that run.
   */
  newRun?: boolean
  /** GitHub #160: a policy object merged as the run layer; the server applies the instance guards (lowering a gate needs a policy admin) */
  policyOverrides?: Record<string, PolicyJson>
}

/** GitHub #209: the 409 `review_run_exists_for_head` problem's extensions: the earlier run on the same head and how it ended. */
export interface ReviewRunExistsForHeadProblem {
  existingRunId: string
  existingStatus: ReviewRunStatus
  existingDryRun: boolean
  existingOutcome: string
  headSha: string
}

// ---------------------------------------------------------------- intake from text

/** What the server made of the text typed into "New review" (`POST /api/review-runs/resolve`). */
export type ReviewIntakeStatus = 'Resolved' | 'Ambiguous' | 'Unresolved'
/** How the text was read: a known link, shorthand or folder (`Pattern`), or by a small model (`Ai`). */
export type ReviewIntakeSource = 'Pattern' | 'Ai'
export type ReviewIntakeKind = 'GitHubPullRequest' | 'LocalFolder' | 'Unknown'
/** `PullRequest`: the PR's own title. `Ai`: written by the model from branch names, commit messages and a diff summary. `HeadCommit`: the fallback. */
export type ReviewIntakeTitleSource = 'PullRequest' | 'Ai' | 'HeadCommit' | 'None'
export type ReviewIntakeStepOutcome = 'Matched' | 'NoMatch' | 'Failed' | 'Info'
export type ReviewIntakeConfidence = 'High' | 'Medium' | 'Low'
export type ReviewIntakePullRequestState = 'Open' | 'Draft' | 'Merged' | 'Closed'

export interface ReviewIntakeStepDto {
  name: string
  outcome: ReviewIntakeStepOutcome
  detail: string
}

/** A folder on the server's machine: its branch against the branch it is compared with. */
export interface ReviewIntakeLocalDto {
  folder: string
  branch: string
  compareTo: string
  ahead: number
  behind: number
  uncommittedFiles: number
}

export interface ReviewIntakeAiDto {
  model: string
  reason: string
  confidence: ReviewIntakeConfidence
  costUsd: number
}

export interface ReviewIntakeCandidateDto {
  /** canonical input (e.g. `lumen/payments-api#612`) that resolves by pattern when checked again */
  text: string
  label: string
  reason: string
}

export interface ReviewIntakeResolutionDto {
  status: ReviewIntakeStatus
  source: ReviewIntakeSource
  kind: ReviewIntakeKind
  /** what "Start review" sends; null unless Resolved */
  request: CreateReviewRunRequest | null
  /**
   * The repo, and for a pull request its number, whenever they were parsed or picked. Set on
   * Unresolved results too (a pull request that parsed but was not found; a folder with nothing to
   * review, where `repo` is the configured repo name).
   */
  repo: string | null
  prNumber: number | null
  /** web root, e.g. https://github.com or the Enterprise Server URL */
  hostUrl: string | null
  /** the link matched the configured GitHub Enterprise Server URL */
  enterprise: boolean
  title: string | null
  titleSource: ReviewIntakeTitleSource
  authorLogin: string | null
  state: ReviewIntakePullRequestState | null
  baseRef: string | null
  headRef: string | null
  local: ReviewIntakeLocalDto | null
  /** set when a model read the text (`source` = 'Ai') */
  ai: ReviewIntakeAiDto | null
  /** set when a model wrote the title (`titleSource` = 'Ai') */
  titleAi: ReviewIntakeAiDto | null
  /** a run already exists for this change */
  existingRunId: string | null
  /** "how we read it", in order */
  steps: ReviewIntakeStepDto[]
  /** a plain sentence when Unresolved, or a warning when Resolved (e.g. the PR is closed) */
  problem: string | null
  /** when Ambiguous */
  candidates: ReviewIntakeCandidateDto[]
}

/** `POST /api/review-runs/{id}/rounds` (contract v0.5): a manual round, same round, with an optional steer. */
export interface ReviewRoundRequest {
  steerPrompt?: string
}

/** `POST /api/review-runs/{id}/close`: an optional reason (at most 2,000 characters), kept in the run's history. */
export interface CloseReviewRunRequest {
  reason?: string
}

export interface ReviewPollingRepoDto {
  repo: string
  host: ReviewHost
  /** empty means every base branch */
  baseBranches: string[]
  includeDrafts: boolean
  skipLabels: string[]
  requireLabel: string | null
  /** path globs a PR must touch to get a run automatically; empty means every PR (GitHub #85) */
  includePaths: string[]
  excludePaths: string[]
  pathMatch: 'any' | 'all'
}

export interface ReviewPollingRepoPassDto {
  repo: string
  openPullRequests: number
  runsStarted: number
  runsRefreshed: number
  commandsHandled: number
  /** the last error this pass hit for the repo (rate limit, 403, network), or null */
  error: string | null
  /** open PRs without a run that the path filter kept from getting one */
  pathSkipped: number
}

export interface ReviewPollingPassDto {
  trigger: 'timer' | 'manual' | (string & {})
  startedAt: string
  finishedAt: string
  /** true when no repo reported an error */
  ok: boolean
  repos: ReviewPollingRepoPassDto[]
}

/** GitHub #100: `GET /api/review-triggers`, the Kafka webhook trigger source's health. */
export interface ReviewTriggerStatusDto {
  enabled: boolean
  healthy: boolean
  state: 'off' | 'stopped' | 'healthy' | 'unhealthy'
  lastMessageAt: string | null
  lastConsumeAt: string | null
  lag: number
  lastError: string | null
  decodeFailures: number
  partitionLag: Record<string, number>
  lastCatchUpAt: string | null
  lastCatchUpReason: string | null
  handled: Record<string, number>
  ignored: Record<string, number>
  failed: Record<string, number>
  pollingIntervalSeconds: number
  unrecognised: number
  fallbackPolls: number
  missed: number
  late: number
  /** GitHub #322: the refresh workers the consumer hands each affected PR's work to, apart from its lag */
  refresh?: ReviewRefreshQueueDto | null
  /** GitHub #321: when the newest message consumed was produced */
  lastMessageProducedAt?: string | null
}

/** GitHub #322: the trigger refresh workers: limits, what runs and waits, the oldest waiting item, counts and time per item. */
export interface ReviewRefreshQueueDto {
  limit: number
  perHostLimit: number
  running: number
  waiting: number
  lanes: number
  oldestWaitingSince: string | null
  oldestWaitingSeconds: number | null
  /** the oldest waiting refresh is past Review:Triggers:RefreshBacklogWarnSeconds */
  backlogged: boolean
  done: number
  failed: number
  retried: number
  coalesced: number
  p50Seconds: number | null
  p95Seconds: number | null
  utilisation: number
}

/** `GET /api/review-polling` (contract v0.5): the polling settings and the last pass, kept in memory. */
export interface ReviewPollingDto {
  enabled: boolean
  intervalSeconds: number
  commandPrefix: string
  repos: ReviewPollingRepoDto[]
  /** a pass is running now */
  running: boolean
  /** null until the first pass since the server started */
  lastPass: ReviewPollingPassDto | null
}

// ---------------------------------------------------------------- the seam

/** One method per contract route. Both implementations reject with `ApiError` on 404/409/422. */
export interface ReviewApi {
  listRuns(filter?: ReviewRunFilter): Promise<ReviewRunListResult>
  getKpis(): Promise<ReviewKpisDto>
  createRun(request: CreateReviewRunRequest): Promise<ReviewRunDetailDto>
  /**
   * `POST /api/review-runs/resolve`: reads free text (a pull request link, `owner/repo#123`, a folder
   * on the server, or a few words) into what "Start review" would send. 422 (`errors.text`) when the
   * text is empty. Nothing is created.
   */
  resolveIntake(text: string): Promise<ReviewIntakeResolutionDto>
  getRun(runId: string): Promise<ReviewRunDetailDto>
  /** One page of an execution's stored summary, from `offset` (Unicode scalars). 404 outside the run. */
  getExecutionSummaryPage(runId: string, executionId: string, offset?: number, limit?: number): Promise<ExecutionTextPageDto>
  /** The raw parts (pack, and per attempt input and output) one execution keeps. 404 outside the run. */
  listExecutionArtifacts(runId: string, executionId: string): Promise<ExecutionArtifactsDto>
  /** One page of a raw part; `attempt` defaults to the last. 404 for an unavailable part or attempt. */
  getExecutionArtifactPage(
    runId: string, executionId: string, part: ExecutionArtifactPart, attempt: number | null, offset?: number, limit?: number,
  ): Promise<ExecutionTextPageDto>
  listExecutionTranscripts(runId: string, executionId: string): Promise<RetainedReviewTranscriptDto[]>
  getExecutionTranscriptEvents(
    runId: string, executionId: string, transcript: RetainedReviewTranscriptDto, offset: number,
  ): Promise<RetainedReviewTranscriptEventsDto>
  /** GitHub #147: the execution's transcripts as an OTLP trace. 404 (masked) outside the viewer's scope. */
  getExecutionTrace(runId: string, executionId: string, options: ExecutionTraceOptions): Promise<OpenTelemetryDocument>
  listFindings(runId: string, status?: FindingStatus): Promise<ListResult<ReviewFindingDto>>
  /** Candidates collate and the verifier dropped, newest iteration first. */
  listDroppedFindings(runId: string): Promise<{ items: DroppedFindingDto[] }>
  /** GitHub #274: every lookup the reviewers made, per iteration and group, with repeats across groups. */
  getContextLookups(runId: string): Promise<ContextLookupsDto>
  refreshRun(runId: string): Promise<void>
  /** GitHub #66: close out the PR's review conversations (also on a merged or closed run). */
  reconcileRun(runId: string): Promise<{ verdicts: { key: string; verdict: string; detail: string }[] }>
  /** A gated round names the gate the viewer saw, so a retry cannot decide a later gate. */
  requestGateRound(runId: string, gateId: string, request: ReviewRoundRequest): Promise<ReviewRunDetailDto>
  /** A manual round away from a human gate. A newly opened gate causes a conflict. */
  requestRound(runId: string, request: ReviewRoundRequest): Promise<ReviewRunDetailDto>
  /**
   * GitHub #320: only the fix check, at the PR's current head, with an optional steer: no round, no reviewer call. 409 when the run is
   * busy, finished, dry or not a live PR, or fix verification is off.
   */
  checkFixes(runId: string, request: ReviewRoundRequest): Promise<FixCheckReportDto>
  /**
   * CARD-2540 (GitHub #297): pause automatic rounds on the run's PR (as `/antiphon pause`), with an optional reason; pushes then start
   * no round until resumed. 409 on a dry, finished or non-PR run.
   */
  pauseRun(runId: string, request: { reason?: string | null; until?: string | null }): Promise<ReviewRunDetailDto>
  /** CARD-2540: resume automatic rounds on the run's PR (as `/antiphon resume`). */
  resumeRun(runId: string, request?: { reason?: string | null }): Promise<ReviewRunDetailDto>
  /**
   * GitHub #344: the viewer ignores the run's pull request in their own review queue (every run and round of it), or stops ignoring it;
   * returns the run as the lists show it.
   */
  setIgnored(runId: string, ignore: boolean): Promise<ReviewRunSummaryDto>
  /** The viewer has this review open now; answers when they last did before this visit (absent the first time). */
  recordVisit(runId: string): Promise<{ lastOpenedAt?: string | null }>
  /** GitHub #374: what the change does, from a deck the run already has; empty without one. */
  runAbout(runId: string): Promise<ReviewRunAboutDto>
  /**
   * Closes the run (GH-56): outstanding work ends, the history stays. 404 out of scope, 409
   * `review_run_finished` for a merged run, 422 for a reason over 2,000 characters; an already
   * closed run comes back unchanged.
   */
  closeRun(runId: string, request: CloseReviewRunRequest): Promise<ReviewRunDetailDto>
  /** GitHub #373: stops the round being reviewed and keeps the review open. 409 `review_round_not_running`. */
  stopRound(runId: string, request: CloseReviewRunRequest): Promise<ReviewRunDetailDto>
  /**
   * GitHub #88/#145: `POST /api/review-runs/{id}/publish-dry-run[?approve=true]`: posts a dry run's recorded review (and
   * with `approve` its recorded approval) to the code host. 409 `review_dry_run_stale` once the PR head has moved,
   * `review_dry_run_published`, `review_dry_run_nothing_recorded`, `review_dry_run_in_progress`, `review_not_a_dry_run`.
   */
  publishDryRun(runId: string, approve: boolean): Promise<ReviewRunDetailDto>
  /**
   * GitHub #145: `POST /api/review-runs/publish-dry-runs`: publishes every unposted dry run whose PR is open and still at the
   * recorded head (newest per PR), with a per-run report; `preview` posts nothing.
   */
  publishDryRuns(request: DryRunBulkPublishRequest): Promise<DryRunBulkPublishDto>
  /**
   * GitHub #145: `POST /api/review-runs/{id}/promote-dry-run[?approve=true]`: posts what the dry run recorded and makes it a
   * live run that continues from the step it stopped at. 409 `review_open_run_exists` (with `openRunId`),
   * `review_dry_run_approval_required`, `review_dry_run_stale`, `review_dry_run_pr_closed`, `review_dry_run_not_promotable`.
   */
  promoteDryRun(runId: string, approve: boolean): Promise<ReviewRunDetailDto>
  /** GitHub #100: the Kafka webhook trigger source's health (instance-wide access). */
  getTriggers(): Promise<ReviewTriggerStatusDto>
  /** Code host polling: the settings and the last pass. */
  getPolling(): Promise<ReviewPollingDto>
  /** Runs one polling pass now (even with the timer off) and returns the same DTO. */
  pollNow(): Promise<ReviewPollingDto>
  respondToFinding(findingId: string, request: FindingResponseRequest): Promise<ReviewFindingDto>
  /** GitHub #190: corrects a classified reply; the correction is recorded as a learn signal. */
  correctReplyIntent(findingId: string, eventId: string, request: ReplyIntentCorrectionRequest): Promise<ReviewFindingDto>
  /** GitHub #320: Confirm fixed (`fixed`) or Still present (`present`) on an unconfirmed fix-check verdict. */
  decideFixVerdict(findingId: string, decision: 'fixed' | 'present'): Promise<ReviewFindingDto>
  respondToRun(runId: string, responses: RunFindingResponse[]): Promise<{ items: ReviewFindingDto[] }>
  /** GitHub #363: sets the finding's Failed events back to Pending and runs one sync pass (refresh does not retry). */
  retryFindingSync(findingId: string): Promise<ReviewSyncRetryResultDto>
  /** GitHub #363: the same for every finding on the run. */
  retryRunSync(runId: string): Promise<ReviewSyncRetryResultDto>
  /** GitHub #280: `q` is a review list query (docs/features/012-review-engine/queue-filters.md). */
  getQueue(scope: QueueScope, login?: string, q?: string): Promise<ListResult<QueueItemDto>>
  assignGate(gateId: string, login?: string): Promise<ReviewGateDto>
  passGate(gateId: string, reason: string): Promise<ReviewGateDto>
  decideGate(gateId: string, request: GateDecisionRequest): Promise<ReviewRunDetailDto>
  /** GitHub #370: takes an approval back until the pull request is merged; the gate opens again. */
  undoGate(gateId: string): Promise<ReviewRunDetailDto>
  /** GitHub #288: the PR's author pings whoever the open gate waits on. */
  nudgeGate(gateId: string): Promise<ReviewNudgeResultDto>
  getDefaultWorkflow(): Promise<WorkflowGraphDto>
  /** The snapshot a run used (`workflowRevisionId`). */
  getWorkflowRevision(revisionId: string): Promise<WorkflowGraphDto>
  getWorkflowPolicy(runId: string, revisionId: string | null): Promise<WorkflowPolicyDto>
  validateWorkflow(graph: WorkflowGraphDto): Promise<WorkflowValidationDto>
  /** The registered steps a draft may add (GH-62 S3); a 404 from a server without the route disables Add step. */
  getWorkflowSteps(): Promise<WorkflowStepCatalogueDto>
  /** 201 summary; 422 `WorkflowSaveRefusalDto` for an invalid graph; 403/404 outside the viewer's grants. */
  saveWorkflowRevision(request: SaveWorkflowRevisionRequest): Promise<WorkflowRevisionSummaryDto>
  /** Saved revisions of one scope, newest first (page size at most 100). */
  listWorkflowRevisions(scope: WorkflowScope, repositoryKey: string | null, page: number, pageSize: number): Promise<ListResult<WorkflowRevisionSummaryDto>>
  /** Who the server acts as; mutations record this viewer as the actor. */
  getMe(): Promise<ReviewViewerDto>
  /** The signed-in viewer's own saved code-host logins (`GET /api/me/identities`). */
  getIdentities(): Promise<ReviewViewerIdentitiesDto>
  /** Saves or clears this viewer's login (`PUT /api/me/identities`). An empty login clears the row. */
  putIdentity(update: ReviewViewerIdentityUpdate): Promise<ReviewViewerIdentitiesDto>
  /**
   * `POST /api/review-runs/demo`: seeds the demo runs and returns their summaries. A 404 means the
   * server has seeding off (`Review:DemoSeedEnabled`). Not in contract v0.2's route table yet.
   */
  seedDemo(): Promise<ListResult<ReviewRunSummaryDto>>
}

function query(params: Record<string, string | undefined>): string {
  const search = new URLSearchParams()
  for (const [key, value] of Object.entries(params)) {
    if (value !== undefined && value !== '') search.set(key, value)
  }
  const text = search.toString()
  return text ? `?${text}` : ''
}

const enc = encodeURIComponent

/** The contract routes, through the shared client helpers (Problem Details → `ApiError`). */
export const httpReviewApi: ReviewApi = {
  listRuns: (filter = {}) =>
    apiGet(
      `/review-runs${query({
        status: filter.statuses?.length ? [...new Set(filter.statuses)].join(',') : filter.status,
        active: filter.active ? 'true' : undefined,
        repo: filter.repo,
        stage: filter.stage,
        q: filter.q,
        gate: filter.gate,
        eval: filter.eval,
        suite: filter.suite,
        case: filter.evalCase,
        variant: filter.variant,
      })}`,
    ),
  getKpis: () => apiGet('/review-runs/kpis'),
  createRun: (request) => apiPost('/review-runs', request),
  resolveIntake: (text) => apiPost('/review-runs/resolve', { text }),
  getRun: (runId) => apiGet(`/review-runs/${enc(runId)}`),
  getExecutionSummaryPage: (runId, executionId, offset, limit) =>
    apiGet(`/review-runs/${enc(runId)}/executions/${enc(executionId)}/summary${query({ offset: offset?.toString(), limit: limit?.toString() })}`),
  listExecutionArtifacts: (runId, executionId) => apiGet(`/review-runs/${enc(runId)}/executions/${enc(executionId)}/artifacts`),
  getExecutionArtifactPage: (runId, executionId, part, attempt, offset, limit) =>
    apiGet(`/review-runs/${enc(runId)}/executions/${enc(executionId)}/artifacts/${enc(part)}${
      query({ attempt: attempt?.toString(), offset: offset?.toString(), limit: limit?.toString() })}`),
  listExecutionTranscripts: (runId, executionId) =>
    apiGet(`/review-runs/${enc(runId)}/executions/${enc(executionId)}/transcripts`),
  getExecutionTranscriptEvents: (runId, executionId, transcript, offset) =>
    apiGet(`/review-runs/${enc(runId)}/executions/${enc(executionId)}/transcripts/${enc(transcript.part)}${
      query({ attempt: transcript.attempt.toString(), taskId: transcript.taskId ?? undefined, offset: offset.toString() })}`),
  getExecutionTrace: (runId, executionId, { content, attempt, part }) =>
    apiGet(`/review-runs/${enc(runId)}/executions/${enc(executionId)}/trace${
      query({ format: 'otlp', attempt: attempt?.toString(), part, content: content ? 'true' : undefined })}`),
  listFindings: (runId, status) => apiGet(`/review-runs/${enc(runId)}/findings${query({ status })}`),
  listDroppedFindings: (runId) => apiGet(`/review-runs/${enc(runId)}/findings/dropped`),
  getContextLookups: (runId) => apiGet(`/review-runs/${enc(runId)}/context-reads`),
  refreshRun: (runId) => apiPost(`/review-runs/${enc(runId)}/refresh`, {}),
  reconcileRun: (runId) => apiPost(`/review-runs/${enc(runId)}/reconcile`, {}),
  requestGateRound: (runId, gateId, request) => apiPost(`/review-runs/${enc(runId)}/rounds`, request, { 'X-Review-Gate-Id': gateId }),
  requestRound: (runId, request) => apiPost(`/review-runs/${enc(runId)}/rounds`, request),
  checkFixes: (runId, request) => apiPost(`/review-runs/${enc(runId)}/fix-check`, request),
  pauseRun: (runId, request) => apiPost(`/review-runs/${enc(runId)}/pause`, request),
  resumeRun: (runId, request) => apiPost(`/review-runs/${enc(runId)}/resume`, request ?? {}),
  runAbout: (runId) => apiGet(`/review-runs/${enc(runId)}/about`),
  recordVisit: (runId) => apiPost(`/review-runs/${enc(runId)}/visit`, {}),
  setIgnored: (runId, ignore) =>
    ignore ? apiPut(`/review-runs/${enc(runId)}/ignore`, {}) : apiDelete(`/review-runs/${enc(runId)}/ignore`),
  stopRound: (runId, request) => apiPost(`/review-runs/${enc(runId)}/stop-round`, request),
  closeRun: (runId, request) => apiPost(`/review-runs/${enc(runId)}/close`, request),
  publishDryRun: (runId, approve) => apiPost(`/review-runs/${enc(runId)}/publish-dry-run${approve ? '?approve=true' : ''}`, {}),
  promoteDryRun: (runId, approve) => apiPost(`/review-runs/${enc(runId)}/promote-dry-run${approve ? '?approve=true' : ''}`, {}),
  publishDryRuns: (request) =>
    apiPost(
      `/review-runs/publish-dry-runs${query({
        repo: request.repo ?? undefined,
        maxAgeDays: request.maxAgeDays ? String(request.maxAgeDays) : undefined,
        outcome: request.outcome && request.outcome !== 'any' ? request.outcome : undefined,
        approve: request.approve ? 'true' : undefined,
        preview: request.preview ? 'true' : undefined,
      })}`,
      {},
    ),
  getTriggers: () => apiGet('/review-triggers'),
  getPolling: () => apiGet('/review-polling'),
  pollNow: () => apiPost('/review-polling/poll', {}),
  respondToFinding: (findingId, request) => apiPost(`/review-findings/${enc(findingId)}/responses`, request),
  correctReplyIntent: (findingId, eventId, request) =>
    apiPost(`/review-findings/${enc(findingId)}/events/${enc(eventId)}/intent`, request),
  decideFixVerdict: (findingId, decision) => apiPost(`/review-findings/${enc(findingId)}/fix-verdict`, { decision }),
  respondToRun: (runId, responses) => apiPost(`/review-runs/${enc(runId)}/responses`, { responses }),
  retryFindingSync: (findingId) => apiPost(`/review-findings/${enc(findingId)}/sync/retry`, {}),
  retryRunSync: (runId) => apiPost(`/review-runs/${enc(runId)}/sync/retry`, {}),
  getQueue: (scope, login, q) => apiGet(`/review-queue${query({ scope, login, q: q || undefined })}`),
  assignGate: (gateId, login) => apiPost(`/review-gates/${enc(gateId)}/assign`, login ? { login } : {}),
  passGate: (gateId, reason) => apiPost(`/review-gates/${enc(gateId)}/pass`, { reason }),
  decideGate: (gateId, request) => apiPost(`/review-gates/${enc(gateId)}/decision`, request),
  undoGate: (gateId) => apiPost(`/review-gates/${enc(gateId)}/undo`, {}),
  nudgeGate: (gateId) => apiPost(`/review-gates/${enc(gateId)}/nudge`, {}),
  getDefaultWorkflow: () => apiGet('/review-workflows/default'),
  getWorkflowRevision: (revisionId) => apiGet(`/review-workflows/revisions/${enc(revisionId)}`),
  getWorkflowPolicy: (runId, revisionId) =>
    apiGet('/review-runs/' + enc(runId) + '/workflow-policy' + (revisionId ? '?revisionId=' + enc(revisionId) : '')),
  validateWorkflow: (graph) => apiPost('/review-workflows/validate', graph),
  getWorkflowSteps: () => apiGet('/review-workflows/steps'),
  saveWorkflowRevision: (request) => apiPost('/review-workflows/revisions', request),
  listWorkflowRevisions: (scope, repositoryKey, page, pageSize) =>
    apiGet('/review-workflows/revisions' + query({ scope, repositoryKey: repositoryKey ?? undefined, page: String(page), pageSize: String(pageSize) })),
  getMe: () => apiGet('/review-me'),
  getIdentities: () => apiGet('/me/identities'),
  putIdentity: (update) => apiPut('/me/identities', update),
  seedDemo: () => apiPost('/review-runs/demo', {}),
}

// ---------------------------------------------------------------- selection

export type ReviewApiMode = 'http' | 'fake'

/** localStorage key; 'fake' (or 'http') overrides the build-time VITE_REVIEW_API. */
export const REVIEW_API_STORAGE_KEY = 'antiphon.reviewApi'

/**
 * Which implementation the review UI talks to. HTTP is the default; the in-memory fake is used only
 * when asked for, by localStorage `antiphon.reviewApi=fake` (so a running client can flip without a
 * rebuild) or `VITE_REVIEW_API=fake`. A stored 'http' wins over a fake build, so the fake banner's
 * "Use HTTP API" works in either case. Storage can throw (private mode, blocked site data), so the
 * read is guarded and falls through to the env value. Storybook and Vitest force the fake through
 * `forceReviewApiMode` (features/review/reviewApi.ts) instead of relying on this.
 */
export function reviewApiMode(env: { VITE_REVIEW_API?: unknown } = import.meta.env as { VITE_REVIEW_API?: unknown }): ReviewApiMode {
  try {
    const stored = window.localStorage.getItem(REVIEW_API_STORAGE_KEY)
    if (stored === 'http' || stored === 'fake') return stored
  } catch {
    // storage unavailable: use the build-time value
  }
  return env.VITE_REVIEW_API === 'fake' ? 'fake' : 'http'
}

/** Sets or clears (null) the localStorage override. Returns false when storage is unavailable. */
export function setReviewApiOverride(mode: ReviewApiMode | null): boolean {
  try {
    if (mode) window.localStorage.setItem(REVIEW_API_STORAGE_KEY, mode)
    else window.localStorage.removeItem(REVIEW_API_STORAGE_KEY)
    return true
  } catch {
    return false
  }
}

// ---------------------------------------------------------------- query keys

const reviewRunDetailsKey = ['reviewRun'] as const

/**
 * Query keys, exactly as the contract's SignalR section names them. `run(id)` prefix-matches
 * `findings(id)`; the list/queue keys are prefixes of their filtered variants.
 */
export const reviewEngineKeys = {
  runs: ['reviewRuns'] as const,
  runList: (filter: ReviewRunFilter) => ['reviewRuns', filter] as const,
  run: (runId: string) => [...reviewRunDetailsKey, runId] as const,
  findings: (runId: string) => [...reviewRunDetailsKey, runId, 'findings'] as const,
  droppedFindings: (runId: string) => [...reviewRunDetailsKey, runId, 'findings', 'dropped'] as const,
  contextLookups: (runId: string) => [...reviewRunDetailsKey, runId, 'context-reads'] as const,
  queue: ['reviewQueue'] as const,
  queueScope: (scope: QueueScope, login: string | undefined, q?: string) => ['reviewQueue', scope, login ?? null, q ?? ''] as const,
  kpis: ['reviewKpis'] as const,
  defaultWorkflow: ['reviewWorkflows', 'default'] as const,
  workflowRevision: (revisionId: string) => ['reviewWorkflows', 'revisions', revisionId] as const,
  workflowPolicy: (runId: string, revisionId: string | null) => ['reviewWorkflows', 'policy', runId, revisionId] as const,
  workflowSteps: ['reviewWorkflows', 'steps'] as const,
  /** not in the SignalR list: a stored summary or raw part page, read when the viewer opens it */
  executionText: (runId: string, executionId: string, part: 'summary' | ExecutionArtifactPart, attempt: number | null) =>
    ['reviewExecutionText', runId, executionId, part, attempt] as const,
  executionArtifacts: (runId: string, executionId: string) => ['reviewExecutionArtifacts', runId, executionId] as const,
  savedRevisions: ['reviewWorkflows', 'saved'] as const,
  savedRevisionPage: (scope: WorkflowScope, repositoryKey: string | null, page: number) => ['reviewWorkflows', 'saved', scope, repositoryKey, page] as const,
  /** not in the SignalR list: the viewer changes only with identity (or the fake's viewer switch) */
  me: ['reviewMe'] as const,
  /** not in the SignalR list: the viewer's own saved code-host logins */
  identities: ['reviewIdentities'] as const,
  /** not in the SignalR list: polled, and replaced by the poll-now result */
  polling: ['reviewPolling'] as const,
  triggers: ['reviewTriggers'] as const,
}

/** A scoped refetch for a known run, or a refetch of all open review data after a content-free event. */
export function reviewRunChangedKeys(runId: string | undefined): ReadonlyArray<readonly unknown[]> {
  return [
    reviewEngineKeys.runs,
    ...(runId ? [reviewEngineKeys.run(runId), reviewEngineKeys.findings(runId)] : [reviewRunDetailsKey]),
    reviewEngineKeys.queue,
    reviewEngineKeys.kpis,
  ]
}


export type TriggerRuleScope = 'instance' | 'org' | 'team' | 'repo' | 'user'
export interface TriggerRepositorySelector {
  topic?: string | null
  customProperty?: { name: string; value: string } | null
  /** GitHub #271: org/team; matches repos whose layer team (CODEOWNERS catch-all first owner, or set on the repo) is this team. */
  layerTeam?: string | null
}

/** GitHub #271: how owners match a file's code owners: the first-listed (primary) owner only, or any owner (the default). */
export type TriggerOwnerPosition = 'first' | 'any'

export type TriggerApplicability = 'layer' | 'authors' | 'owners'

export interface TriggerRuleSettings {
  selector?: TriggerRepositorySelector | null
  enrollBySelector?: boolean | null
  maxRunsPerDay?: number | null
  maxRoundsPerDay?: number | null
  maxUsdPerDay?: number | null
  /** GitHub #303: a review.cap.warning once per UTC day at each of these percentages (1 to 100) of each daily limit. */
  notifyAtPercent?: number[] | null
  /** GitHub #303: a review.cap.warning once per UTC day when the scope's spend reaches this many USD. */
  notifyAtUsd?: number | null
  /** GitHub #303: a chat channel (provider:conversationId) and logins told of the scope's cap notices. */
  notify?: CapNotifyTargets | null
  appliesTo?: TriggerApplicability[] | 'authors' | null
  ownerPosition?: TriggerOwnerPosition | null
  paths?: TriggerPathRule[] | null
  lockedFields?: (keyof TriggerRuleSettings)[] | null
  reason?: string | null
  start?: 'Auto' | 'Label' | 'Command' | 'Off' | null
  updates?: 'Auto' | 'Command' | 'Off' | null
  updateDebounceSeconds?: number | null
  /** GitHub #308: the longest a round waits after the first unreviewed push, however often pushes reset the debounce. */
  updateDebounceMaxSeconds?: number | null
  includeDrafts?: boolean | null
  baseBranches?: string[] | null
  skipLabels?: string[] | null
  /** GitHub #272: PR author logins (with * and ? wildcards) that never get an automatic review. */
  skipAuthors?: string[] | null
  /** GitHub #272: when set, only these PR authors get an automatic review. */
  onlyAuthors?: string[] | null
  optInLabel?: string | null
  includePaths?: string[] | null
  excludePaths?: string[] | null
  pathMatch?: 'any' | 'all' | null
  baseMoved?: 'Auto' | 'Off' | null
  commandsOnUnenrolledRepos?: boolean | null
  requireLabel?: string | null
  allowSkipLabel?: boolean | null
  /** GitHub #273: size guard; an oversized PR needs a command (or the opt-in label, with sizeAction label) to start. */
  maxChangedFiles?: number | null
  maxChangedLines?: number | null
  sizeAction?: 'command' | 'label' | null
  /** GitHub #307: what GitHub's Re-request review does on a head the run already reviewed (default nothing: one reply). */
  reRequest?: 'nothing' | 'rerun' | null
  /** GitHub #307 (instance rule only): org/team names whose review requests count when the bot belongs to the team. */
  reviewRequestTeams?: string[] | null
  /** GitHub #351: whether a listed team's request needs the bot in the team */
  reviewRequestTeamsMembership?: 'required' | 'not-required' | null
  /** GitHub #397: off ignores a listed team's review requests here, without a reply. */
  reviewRequests?: 'on' | 'off' | null
  /** GitHub #397: manual ignores the review requests GitHub makes from CODEOWNERS. */
  reviewRequestSource?: 'any' | 'manual' | null
}

export type TriggerPathBehavior = 'start' | 'updates' | 'updateDebounceSeconds' | 'baseMoved'

export interface TriggerPathRule extends Pick<TriggerRuleSettings, TriggerPathBehavior> {
  match?: string[] | null
  owners?: string[] | null
  ownerPosition?: TriggerOwnerPosition | null
}

export interface TriggerRuleOrigin {
  scope: string
  key: string
  source: string
  revision?: number | null
  displayName?: string | null
}

export interface TriggerRule {
  origin: TriggerRuleOrigin
  settings: TriggerRuleSettings
  runsToday?: number | null
  roundsToday?: number | null
  spentTodayUsd?: number | null
  updatedBy?: string | null
  updatedAt?: string | null
  deleted: boolean
}

export interface TriggerRepoFile {
  headSha: string
  fileSha?: string | null
  appliedFileSha?: string | null
  triggers?: TriggerRuleSettings | null
  error?: string | null
  warnings: string[]
}

interface TriggerResolution {
  /** The rules of the layers, from the widest to the narrowest. For a rule's inherited values: the other layers only. */
  contributions?: TriggerRule[]
  repoFile?: TriggerRepoFile | null
  runsToday?: number | null
  roundsToday?: number | null
  spentTodayUsd?: number | null
  effective: TriggerRuleSettings
  provenance: Partial<Record<keyof TriggerRuleSettings, TriggerRuleOrigin>>
  locks?: Partial<Record<keyof TriggerRuleSettings, TriggerRuleOrigin>> | null
}

export interface TriggerOverride {
  id: string
  repositoryId: string
  repo: string
  pr?: number | null
  userLogin?: string | null
  rule: TriggerRuleOrigin
  fields: string[]
  reason: string
  actor: string
  createdAt: string
  removedAt?: string | null
  removedBy?: string | null
}

export interface TriggerFileExplanation {
  file: string
  owners?: { teams: string[]; users: string[]; source: string; primary?: string | null } | null
  matchedPathRuleIndex?: number | null
  pathRule?: TriggerRuleOrigin | null
  ownerPosition?: TriggerOwnerPosition | null
  ownerRules?: { rule: TriggerRuleOrigin; position: TriggerOwnerPosition }[] | null
  start: TriggerRuleSettings['start']
  updates: TriggerRuleSettings['updates']
}

export interface TriggerRequestOutcome {
  result: string
  reason: string
  decidingRule?: TriggerRuleOrigin | null
}

export interface TriggerExplanation extends TriggerResolution {
  /** GitHub #397: what a listed team's review request, the same one made by GitHub from CODEOWNERS, and a mention would do now. */
  requests?: {
    teamRequest: TriggerRequestOutcome
    codeOwnersRequest: TriggerRequestOutcome
    mention: TriggerRequestOutcome
    /** A lock that makes a narrower rule's start count for nothing, in words. */
    startLock?: string | null
  } | null
  approvalEvents?: TriggerDecision[]
  files?: TriggerFileExplanation[] | null
  changedFileCount?: number | null
  evaluatedPathCount?: number | null
  filesCutShort?: boolean
  decidingFiles?: Partial<Record<TriggerPathBehavior, string>> | null
  enrollment?: string | null
  result: string
  reason: string
  needsChangedPaths: boolean
  conflicts?: { field: string; firstTeam: string; secondTeam: string; winner: string }[] | null
  blocked?: { field: string; lock: TriggerRuleOrigin; attempt?: TriggerRuleOrigin | null }[] | null
  overrides?: TriggerOverride[] | null
  /** GitHub #308: the tracked PR's run waits for a debounced round. */
  pendingRound?: { latestHead: string; dueAt: string; maxDueAt?: string | null; debounceSeconds: number } | null
}

export interface TriggerRepository {
  repositoryId: string
  fullName: string
  owner: string
  source: string
  layerTeam?: string | null
  layerTeamSource?: string | null
  enrolledBy?: string | null
  enrolledAt?: string | null
  lastEventAt?: string | null
  metadata?: { topics?: string[] | null; customProperties?: Record<string, string[]> | null } | null
  prEvents7d: number
  start: TriggerRuleSettings['start']
  updates: TriggerRuleSettings['updates']
}

export interface TriggerDecision {
  id: string
  createdAt: string
  repositoryId: string
  repo: string
  pr: number
  headSha: string
  event: string
  result: string
  reason: string
  decidingScope?: string | null
  decidingKey?: string | null
  decidingSource?: string | null
  decidingRevision?: number | null
  decidingFile?: string | null
  filesCutShort?: boolean
  overrides?: TriggerOverride[] | null
}

export interface TriggerCoverageGroup {
  kind: string
  eventType: string | null
  action: string | null
  reason: string
  count: number
  firstSeen: string
  lastSeen: string
  fallbackChangedShare: number | null
}

/**
 * GitHub #308: a debounced round: it reviews `latestHead` (`reviewedHead` was reviewed last) at `dueAt`, the last push plus
 * `debounceSeconds` or `maxDueAt` (the first unreviewed push plus `updateDebounceMaxSeconds`), whichever is sooner.
 */
export interface ReviewPendingRoundDto {
  latestHead: string
  reviewedHead?: string | null
  dueAt: string
  maxDueAt?: string | null
  debounceSeconds: number
  updatesSinceReview: number
  lastPushAt?: string | null
  lastPushBy?: string | null
  /** Automatic rounds are paused on the PR: the round is refused when it falls due unless they resume first. */
  paused: boolean
}

/** GitHub #303: where a cap's notices go besides the review.cap.* events. */
export interface CapNotifyTargets {
  channel?: string | null
  users?: string[] | null
}

/** GitHub #303: a PR a reached trigger budget skipped today. */
export interface CapSkippedPr {
  repo: string
  pr: number
  headSha: string
  at: string
}

/** GitHub #303: an open cap notice: a reached cap or a warning, of a trigger budget scope or a credential profile. */
export interface CapNotice {
  id: string
  capKind: 'runs' | 'rounds' | 'usd' | 'credentialSpend'
  scope: 'Org' | 'Team' | 'Repo' | 'Profile'
  key: string
  label: string
  event: 'reached' | 'warning'
  threshold: string | null
  limit: number | null
  used: number
  window: string
  windowStart: string | null
  resetsAt: string | null
  blocked: number
  firstRepo: string | null
  firstPr: number | null
  firstRunId: string | null
  createdAt: string
  skipped: CapSkippedPr[]
  text: string
}

export interface CapRunStarted {
  repo: string
  pr: number
  runId: string | null
  existing: boolean
  error: string | null
}

const triggersPath = '/review-triggers'
const triggerRulePath = (scope: TriggerRuleScope, key: string) =>
  `${triggersPath}/rules/${scope}/${encodeURIComponent(key)}`

export const reviewTriggerApi = {
  repos: (state: 'enrolled' | 'seen') => apiGet<TriggerRepository[]>(`${triggersPath}/repos?state=${state}`),
  enroll: (id: string, enrolled: boolean) =>
    apiPut<TriggerRepository>(`${triggersPath}/repos/${encodeURIComponent(id)}/enrollment`, { enrolled }),
  setLayerTeam: (id: string, team: string | null) =>
    apiPut<Pick<TriggerRepository, 'repositoryId' | 'layerTeam' | 'layerTeamSource'>>(
      `${triggersPath}/repos/${encodeURIComponent(id)}/layer-team`, { team }),
  overrides: (scope: TriggerRuleScope, key: string) =>
    apiGet<TriggerOverride[]>(`${triggerRulePath(scope, key)}/overrides`),
  rule: (scope: TriggerRuleScope, key: string) => apiGet<TriggerRule>(triggerRulePath(scope, key)),
  inherited: (scope: TriggerRuleScope, key: string) => apiGet<TriggerResolution>(`${triggerRulePath(scope, key)}/inherited`),
  revisions: (scope: TriggerRuleScope, key: string) => apiGet<TriggerRule[]>(`${triggerRulePath(scope, key)}/revisions`),
  save: (scope: TriggerRuleScope, key: string, settings: TriggerRuleSettings) =>
    apiPut<TriggerRule>(triggerRulePath(scope, key), settings),
  delete: (scope: TriggerRuleScope, key: string) => apiDelete(triggerRulePath(scope, key)),
  explain: (repo: string, pr: number) => apiPost<TriggerExplanation>(`${triggersPath}/explain`, { repo, pr }),
  decisions: (filters: { repositoryId?: string; pr?: number; runId?: string; limit?: number }) =>
    apiGet<TriggerDecision[]>(triggersPath + '/decisions' + query(Object.fromEntries(
      Object.entries(filters).filter(([, value]) => value != null).map(([key, value]) => [key, String(value)]),
    ))),
  coverage: () => apiGet<TriggerCoverageGroup[]>(triggersPath + '/coverage'),
  /** GitHub #303: the open cap notices for the banner. */
  caps: () => apiGet<CapNotice[]>(triggersPath + '/caps'),
  /** GitHub #303: a review of each PR a reached budget skipped (that the viewer can see). */
  runSkipped: (id: string) => apiPost<{ started: CapRunStarted[] }>(`${triggersPath}/caps/${encodeURIComponent(id)}/run-skipped`, {}),
}
