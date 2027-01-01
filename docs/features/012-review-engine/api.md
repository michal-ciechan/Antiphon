# Review engine API contract (v0.5)

Status: working contract for the first implementation slice, 2026-11-22; v0.4 (failure policy) and v0.5 (polling and
manual rounds) 2026-11-23. The client builds against
it with a fake implementation first. The server then implements the same routes. Change this file
first when the contract changes. Owner design: [design.md](design.md).

## Conventions

- Routes follow [project-context.md](../../project-context.md): `/api/review-*`, kebab-case plural,
  camelCase JSON.
- Enums serialise as **PascalCase strings** (the server's `JsonStringEnumConverter` has no naming
  policy).
- Ids are GUID strings. Times are ISO-8601 UTC. Money is `costUsd: number`; the client formats it
  (under $1 → rounded cents, otherwise rounded dollars).
- Errors are Problem Details from the `HttpException` hierarchy: 404 unknown id, 403 not allowed
  (e.g. the author deciding their own gate), 409 stale or illegal transition (e.g. dismissing an open
  blocker), 422 validation. Intake and Refresh can also return 503 when the code host fails, with a
  code of `review_code_host_rejected`, `review_code_host_rate_limited`,
  `review_code_host_unavailable` or `review_code_host_too_large`.
- Lists return `{ items: T[], total: number }`.
- GitHub #113: a request may carry a BYOA key (`X-Antiphon-Api-Key`) instead of a session. It runs as
  the key's owner and needs the scope its route names: `reviews.read` for reads, `reviews.dryrun` for
  `POST /api/review-runs` with `dryRun: true`, `resolve` and workflow `validate`,
  `reviews.write` for other BYOA-enabled writes (including a run that is not a dry run and `publish-dry-run`,
  which posts to the code host; GitHub #144), and `reviews.approve` for `publish-dry-run?approve=true` (on top of `reviews.write`) and
  `POST /api/review-gates/{id}/decision`. Otherwise 403 `byoa_scope_required`. The BYOA requests made
  against a run are `GET /api/byoa/activity?reviewRunId=`. Contract: [BYOA API](../014-byoa/api.md).
- GitHub #133: the key may also be sent as `Authorization: Bearer byoa_...`. A finding response or gate
  decision made with a key is stored "via BYOA" (`FindingEventDto.viaByoa`, `ReviewGateDto.decidedViaByoa`),
  and the code-host reply and `antiphon/approval` status say "via BYOA" after the person's name. A gate
  decision, or a response that dismisses a finding or clears a blocker (`Dismiss`, `NotABlocker`), made with
  a key answers with the usual body plus `hint`: the rule not to approve unless asked.

## Enums

```ts
type ReviewHost = 'GitHub' | 'Local'
type ReviewRunStatus = 'Queued' | 'Running' | 'AwaitingFixes' | 'AwaitingChecks' | 'AtGate' | 'Approved' | 'AwaitingMerge' | 'Merged' | 'Closed' | 'Failed'
// GitHub #282: AwaitingChecks is a clean round waiting at await-checks for the PR's required status checks (waitingOn Bot while they run,
// Author once one failed). See required-checks.md.
type ReviewStage = 'Intake' | 'Categorise' | 'Select' | 'Review' | 'Collate' | 'Verify' | 'Publish' | 'AwaitingFixes' | 'HumanGate' | 'Approval' | 'BranchMaintenance' | 'Done'
type NodeKind = 'Code' | 'Decision' | 'Completion' | 'Agent' | 'FanOut' | 'Join' | 'Gate' | 'Wait' | 'Prompt' | 'Extension'
  | 'Command' // CARD-2424: an allowlisted executable on the pinned head; off unless Review:CommandNodesEnabled and Review:ScriptExtensionsEnabled
type NodeStatus = 'Pending' | 'Running' | 'Succeeded' | 'Failed' | 'Skipped' | 'Waiting' | 'NotReached'
  | 'FailedContinued' // v0.4: failed, and its onFailure: continue policy let the run go on (design 3.4.1)
type Severity = 'Nit' | 'Minor' | 'Major' | 'Blocker'
type FindingStatus = 'Open' | 'WillFix' | 'Fixed' | 'Disputed' | 'Dismissed' | 'Deferred' | 'Outdated' | 'Accepted'
type SyncState = 'NotApplicable' | 'Pending' | 'Synced' | 'Failed'
type FindingAction = 'WillFix' | 'Fixed' | 'Dismiss' | 'Dispute' | 'Question' | 'Defer' | 'NotABlocker' | 'Reply'
type ReasonCategory = 'FalsePositive' | 'ByDesign' | 'OutOfScope' | 'AcceptedRisk' | 'FixLater' | 'Duplicate' | 'StylePreference'
type DismissScope = 'Instance' | 'Path' | 'Repo' | 'Team'
type GateKind = 'ReviewGate' | 'ApprovalGate' | 'DisputedFindings' | 'LearnProposal'
type GateDecision = 'Approve' | 'AnotherRound' | 'Close'
type QueueItemStatus = 'Unassigned' | 'Assigned' | 'InProgress' | 'Done'
type Transport = 'Http' | 'Seat' | 'OneShot'
type ReviewIntakeStatus = 'Resolved' | 'Ambiguous' | 'Unresolved'
type ReviewIntakeSource = 'Pattern' | 'Ai' // how the "New review" text was read
type ReviewIntakeKind = 'GitHubPullRequest' | 'LocalFolder' | 'Unknown'
type ReviewIntakeTitleSource = 'PullRequest' | 'Ai' | 'HeadCommit' | 'None'
```

## DTOs

```ts
interface ReviewSubjectDto {
  id: string; host: ReviewHost; repo: string /* owner/name */; prNumber: number | null
  repositoryKey: string | null /* immutable repository identity issuer|id captured at intake (ReviewSubjects.ProviderRepositoryKey); the key a Repository-scoped workflow save takes (GH-62 S2); null for local and legacy subjects captured without one */
  title: string; url: string | null; authorLogin: string; authorDisplayName: string | null
  authorResolvedBy: string | null /* GitHub #346: for a PR a service account opened, the deciding signal: 'requested-by', 'co-authored-by', 'commit-author', 'ticket', 'branch', 'model' (a decision chain chose between people), or 'unknown' (nothing named anyone; authorLogin stays the service account). Null for a PR a person opened. design 11.5 */
  openedByLogin: string /* the account that opened the PR; differs from authorLogin when the author was resolved. The q qualifier openedby: tests it (GitHub #346) */
  baseRef: string; headRef: string; baseSha: string; headSha: string
  owners: { kind: 'Team' | 'User'; name: string }[] /* code owners of the changed paths */
  authorResolution?: { by: string; candidates: { login: string; signal: string; evidence: string }[]; modelPick: string | null; modelConfidence: number | null; modelProblem: string | null; commitsProblem: string | null; at: string } | null /* GitHub #346: every person a signal named with what it read, the model's pick and confidence when it chose, why no model chose or the commits were not read; null when the author was not resolved */
}

interface BlastRadiusDto { reach: number; externalContract: number; data: number; rollbackAtRelease: number; reversalAfterMonths: number; exposure: number } // 1-5 each, or null when not categorised

interface ReviewRunSummaryDto {
  id: string; subject: ReviewSubjectDto; status: ReviewRunStatus; stage: ReviewStage
  round: number; botOnlyRounds: number; needsHumanApproval: boolean | null
  openFindings: number; openBlockers: number
  openBelowBar: number /* GitHub #267: open findings placed below their round's bar; part of openFindings, none blocks */
  openGate?: ReviewOpenGateDto | null /* The newest open gate. A queue item's own gate can differ. */
  checks?: { headSha: string; state: 'passed' | 'pending' | 'failed' | 'none' | 'off'; passed: number; total: number; summary: string; readAt: string; checks: { name: string; state: 'passed' | 'failed' | 'pending' | 'expected'; url: string | null; description: string | null /* GitHub #337: the code host's line about it */; waitsForApprovals: boolean /* GitHub #337: waiting, and its description speaks of approvals */ }[]; unknown: boolean /* GitHub #333: could not be read (CI unknown) */; latest?: /* GitHub #333: a behind run's checks on the PR's latest head, same shape */ object | null; watching: boolean /* GitHub #337: approved under WaitForChecks watch; the checks are read after the approval */; announced: string | null /* GitHub #337: the failed set a watched run last announced */ } /* GitHub #283: the required checks as await-checks last read them on the current head; absent until then or after a push */
  clean: boolean /* GitHub #283: no open finding above the bar and every required check passed on the head (checks state passed, none or off) */
  openAdvice: number /* Open worth-advice majors (#267) and visible out-of-diff advice of any severity (#348) */
  /* Run list: openFindings includes out-of-diff advice. A below-bar row counts only in openBelowBar
     for the clean calculation. openBlockers, openMajors, openMinors and openNits exclude all
     out-of-diff advice. A worth-advice major still counts in openMajors. */
  models: string[] /* distinct resolved models used, e.g. 'jev-1.14.0', 'gpt-5.6-luna' */
  costUsd: number /* actual + estimated */; costActualUsd: number /* API calls */; costEstimatedUsd: number /* seat API-equivalent */
  costSupersededUsd: number /* GitHub #279: what reviewer calls a push superseded (or a close stopped) spent before they were stopped; part of costUsd */
  blastRadius: BlastRadiusDto | null
  dryRun: boolean /* GitHub #88: the run sends nothing to the code host; see dryRunWrites */
  startedAt: string; updatedAt: string
  waitingOn: 'Author' | 'Humans' | 'Bot' | null
}

interface NodeExecutionDto {
  id: string; nodeId: string; iteration: number; kind: NodeKind; status: NodeStatus
  itemKey: string | null /* fan-out item, e.g. the reviewer group 'security' */
  outcome: string | null /* the outgoing edge label taken, e.g. 'moved', 'clean' */
  provider: string | null; model: string | null; transport: Transport | null
  cliName?: string | null /* GitHub #120: the one-shot CLI profile that ran it, e.g. 'claude-code', 'codex'; null for other transports */
  cliVersion?: string | null /* GitHub #120: the version that CLI's executable reported (--version); null when unknown */
  cacheStatus?: 'hit' | 'miss' | 'bypassed' | null /* GitHub #118: what the model-call cache did; null when it was not in play */
  cacheKey?: string | null /* GitHub #118: the first cached call's key (SHA-256 hex) */; cacheSavedUsd?: number /* GitHub #118: what the hits cost when first made */
  cacheReason?: string | null /* GitHub #136: the one-line reason for the cache status, kept when the step ran; details at GET .../nodes/{executionId}/cache */
  inputTokens: number; outputTokens: number; costUsd: number
  costSource?: string | null /* GitHub #152: 'cli', 'price-table', 'mixed' or 'unpriced'; GitHub #279: 'estimate' for a stopped call's estimated usage; null when not recorded */
  costTable?: string | null /* GitHub #152 follow-up: the table that priced costUsd: a Review:Providers table's Name, the CLI and version whose built-in table did ('claude-code 2.1.261'), or both */
  startedAt: string | null; completedAt: string | null; summary: string | null
  warnings?: string[] | null
  decision?: NodeDecisionDto | null /* GH-61: Decision executions; also a Completion execution with answer traces or stored calls (GitHub #104, #128) */
  prompt?: NodePromptDto | null /* GH-63: Prompt executions only */
  approval?: NodeApprovalDto | null /* GitHub #117: needs-human-approval and bot-approve executions only */
  summaryTruncated?: boolean /* GH-61 S-PAY: summary is a preview; page the rest from .../summary */
  summaryLength?: number | null /* when truncated: body length in Unicode scalars, without the warning block */
}

interface NodePromptDto {
  fields: { key: string; value: string }[] | null /* the accepted output-schema values in ordinal key order (jsonb keeps none); null after a failure */
  attempts: { provider: string; outcome: string; model: string | null; inputTokens: number; outputTokens: number
    costUsd: number; costBasis: string; latencyMs: number }[] /* every completion-chain call, in order */
  failureReason: string | null /* Failed or FailedContinued: the executor's reason, without the continue prefix */
}

interface NodeDecisionDto {
  changeKind: string | null /* categorise */
  scores: { reach: number; externalContract: number; data: number; rollbackAtRelease: number; reversalAfterMonths: number; exposure: number } | null /* categorise, 1-5 each */
  categories: string[] | null /* categorise */
  selectedChecks: { id: string; title: string | null }[] | null /* select: the candidates marked selected */
  answers?: DecisionAnswerTrace[] | null /* GitHub #104: per-question confidence, threshold, provider, model and escalations;
    GitHub #156: a sampled question's `sampling` { aggregate: 'max' | 'majority'; samples: { sample; value; score; confidence;
    probabilities; refused; provider; model }[]; aggregateValue; flipped; spread; varianceThreshold; highVariance;
    firstEntry?; route?; routeOutcome? } (the follow-up adds the last three: first-entry sampling and where a high-variance answer
    went); GitHub #156 follow-up: a gate-driving answer's `margin` { gate; probability; cutoff; distance; margin?; uncertain;
    route?; outcome? }, its distance from the cut-off of the human-approval rule it drives */
  calls?: { chain: string; entry: number; provider: string; transport: string; model?: string | null; outcome: string
    questions: string[] /* at most 16 */; questionCount: number; inputTokens: number; outputTokens: number
    costUsd: number; costBasis: string; latencyMs: number; startedAt?: string | null }[] | null
    /* GitHub #128: every chain call of a Decision or Completion execution, in order; the first 64, text cut to 128 characters; null for older rows */
  callsOmitted?: number /* GitHub #128: calls past the 64-call cap */
}

interface ReviewIterationDto {
  iteration: number; round: number; startedAt: string
  trigger: string /* 'opened' (polling found the PR) | 'manual' | 'push' (Refresh saw a new head) | 'recheck' (Refresh of a failed run, or a requested round) | 'comment:<id>' (a PR comment command) | 'another-round' | 'base-moved' … */
  baseSha: string | null; headSha: string | null /* what this iteration reviewed; the next delta starts from headSha */
}

interface ReviewRunDetailDto extends ReviewRunSummaryDto {
  categories: string[]
  workflowRevisionId: string | null
  iterations: ReviewIterationDto[]
  nodes: NodeExecutionDto[]          // every execution across iterations
  gates: ReviewGateDto[]
  dryRunWrites: DryRunWriteDto[]     // GitHub #88: what a dry run would have sent, in order; empty for a live run
}

interface DryRunWriteDto {
  at: string
  kind: 'review' | 'reply' | 'resolve' | 'status' | 'approve' | 'update-branch' | 'merge' | 'comment' | 'reaction'
    | 'published' | 'published-approval'
    /* the first nine are held writes; 'published' and 'published-approval' record a later publish-dry-run */
  sha: string | null /* the head it was for: review, status, approve, update-branch, merge, published, published-approval */
  summary: string /* one line, e.g. 'review with 3 inline comments'; a published write ends '(by <login>)' */
  body: string | null /* the text it would have posted (review, reply, approve, comment); for 'published', the posted review's URL */
  comments: { path: string; line: number; body: string }[] | null /* 'review' only: the inline comments */
}

interface FindingEventDto {
  id: string; action: FindingAction; actorLogin: string; actorDisplayName: string | null
  reasonCategory: ReasonCategory | null; scope: DismissScope | null; text: string | null
  syncState: SyncState; createdAt: string
  viaByoa: boolean /* GitHub #133: responded through a BYOA key */
  intent?: ReplyIntentDto | null /* GitHub #190: an imported reply's classification, or a person's correction of it */
}

/* GitHub #190. classifier: 'model' | 'regex' (fast path) | 'regex-fallback' | 'user' (a correction) */
interface ReplyIntentDto {
  outcome: 'Fixed' | 'FixClaimed' /* says fixed, not verified */ | 'PartlyFixed' /* GitHub #384 */ | 'WillFix' | 'Requested' | 'FixedOrWillFix' /* rows from before GitHub #382 */ | 'Accepted' | 'Deferred' | 'FalsePositive' | 'ByDesign' | 'WrongDirection' | 'StandingInstruction' | 'Question' | 'Other'
  standingInstruction: boolean; confidence: number | null /* the model's */; instruction: string | null
  scope: 'PullRequest' | 'Path' | 'Repo' | 'Team' | null; scopePath: string | null /* glob for 'Path' */; classifier: string
  classified?: ReplyIntentDto | null /* the classifier's reading, when corrected */
  pick?: string | null /* GitHub #382: the classifier's answer, when a rule recorded another outcome */; note?: string | null /* why, or the commit that backs a fix */
  option?: string | null /* GitHub #388: the outcome's name in the policy's own list */; optionSet?: string | null /* that list's hash; absent for the built-in list */
  judgement?: ReplyJudgementDto | null /* GitHub #388: when a bar applied */
  correctedBy?: string | null; correctedAt?: string | null
}

/* GitHub #388. The first reading against the bar, and the judge's when it was below. */
interface ReplyJudgementDto {
  bar?: number | null; first: ReplyReadingDto; escalated: boolean; judge?: ReplyReadingDto | null; decidedBy: 'first' | 'judge'
  reason?: string | null /* why there was no score to compare, or no answer from the judge */
}
interface ReplyReadingDto { outcome: string /* as offered, e.g. will_fix */; intent: string /* as ReplyIntentDto.outcome */; confidence?: number | null; provider?: string | null; model?: string | null }

interface ReviewFindingDto {
  partlyFixed: boolean; remaining: string | null /* GitHub #384: open and partly fixed; what a reply says is left */
  // GitHub #386: fixCheck.verdict can be 'exempted': the commit claimed as the fix only changes the rule's configuration (citation names it)
  fixRequest?: { by: string; from: string | null; at: string } | null /* GitHub #383: a fix asked for on the thread that has not arrived */
  id: string; runId: string; key: string /* F1 */; checkId: string | null; checkWhy: string | null /* @humans text */
  severity: Severity; flags: string[] /* 'security', 'data-loss' */; bypassesRoundBar: boolean
  confidence: number; filePath: string; lineStart: number | null; lineEnd: number | null
  anchor: string; title: string; body: string; suggestion: string | null
  hunk: string | null /* unified-diff hunk around the anchor at the reviewed head */
  status: FindingStatus; roundRaised: number; posted: boolean; syncState: SyncState
  externalThreadUrl: string | null; events: FindingEventDto[]
  verification?: ReviewVerification | null; verifierFacts?: number | null; placedBy?: 'reviewer' | 'facts' | null /* GitHub #155 */
  /* GitHub #167: where publish put it, read from the stored placement (#155); a finding posted before that is read from its thread */
  placement: 'inline' | 'summary' | 'belowBar' | 'notPosted' /* notPosted: not placed yet, or another reviewer's imported thread */
  blocksMerge?: boolean /* on the findings list: this finding holds the bot's approval now, by the rule the approval step uses; absent on a response's own result */
  placementReason: string /* the bar's rule that decided it; says when it was kept in Antiphon (a dry run) */
  roundBar: { round: number; row: number /* the rounds.post row */; minSeverity: string; minConfidence: number; placementScore: string
             nitsInline: boolean; maxNits: number | null; score: number; scoredBy: 'reviewer' | 'facts' } | null /* from the run's stamped policy, else the instance policy */
}

interface FindingResponseRequest {
  action: FindingAction; reasonCategory?: ReasonCategory; scope?: DismissScope; text?: string
}

interface ReviewOpenGateDto {
  /* Runs list only, on a human review or approval gate with a behind head or pending round.
     Use the matching full gate on detail and the queue item's own gate in the queue. */
  allowedDecisions?: GateDecision[]
  viewerCanDecide?: boolean
  viewerCannotDecideReason?: string | null
  id: string; kind: GateKind; nodeId: string | null; title: string; assignee: string | null; openedAt: string
  assigneeLogin: string | null; addressedTo: string[]; reasonDetails: GateReason[]; teamKey: string | null
  hostApproval?: HostApprovalNote | null /* GitHub #334: the recorded approval. Only an undismissed note flags the run. */
}

interface ReviewGateDto {
  id: string; runId: string; kind: GateKind; status: QueueItemStatus
  teamKey: string | null; assigneeLogin: string | null; assigneeDisplayName: string | null
  openedAt: string; decidedAt: string | null; decidedBy: string | null
  decision: GateDecision | null; steerPrompt: string | null; reasons: string[] /* why a human is needed */
  reasonDetails: GateReason[] /* GitHub #227: reasons as data */
  allowedDecisions: GateDecision[]
  viewerCanDecide: boolean; viewerCannotDecideReason: string | null /* e.g. 'You are the author' */
  passes: { login: string; reason: string; at: string }[]
  decidedViaByoa: boolean /* GitHub #133: decidedBy decided through a BYOA key */
  hostApproval: HostApprovalNote | null /* GitHub #334: an approval on the code host the gate saw */
  /* GitHub #371 (Review:Policy:SmallPushLines): a person's approval of an earlier head, kept after a small push or withdrawn, and why. */
  earlierApproval: { login: string; approvedHead: string; action: 'kept' | 'withdrawn'; lines: number | null; limit: number; why: string } | null
}

/* GitHub #334: action approved | carried decided the gate; flagged | older are shown only (Review:Policy:AcceptHostApproval). */
interface HostApprovalNote {
  login: string; reviewId: string | null; commitSha: string | null; submittedAt: string
  action: 'approved' | 'carried' | 'flagged' | 'older'; reviewedHead: string; commitsSince: number | null
  seenAt: string; dismissedAt: string | null
}

interface GateDecisionRequest { decision: GateDecision; steerPrompt?: string; findings?: Record<string, GateDecision> /* GitHub #336: DisputedFindings only */ }

interface QueueItemDto {
  gate: ReviewGateDto; run: ReviewRunSummaryDto
  ageWorkingMinutes: number; slaWorkingMinutes: number; slaState: 'Ok' | 'Warn' | 'Breached'
}

interface ReviewViewerDto { login: string; displayName: string | null; teams: string[] }

interface ReviewKpisDto {
  inReview: number; waitingOnHumans: number; averageRounds: number; costTodayUsd: number
  costPerAcceptedFindingUsd: number | null
  modelUsage: { model: string; provider: string; transport: Transport; calls: number; costUsd: number }[]
}

interface WorkflowGraphDto {
  name: string; revisionId: string | null; hash: string
  sections: { id: string; title: string; nodeIds: string[]; collapsed: boolean /* default display state */ }[]
  nodes: { id: string; kind: NodeKind; run: string | null; description: string | null; params: Record<string, unknown> }[]
  edges: { from: string; to: string; label: string | null; maxIterations: number | null; isBackEdge: boolean
           overflow: string | null /* gate opened past maxIterations; required on limited back edges */; description: string | null }[]
}

/* At a human review or approval gate, only a person's POST can choose AnotherRound.
   Send that gate's ID in X-Review-Gate-Id. A missing or stale ID returns 409 review_gate_changed.
   A request naming a gate cannot start a plain recheck. BYOA keys with reviews.write can request
   ordinary rounds. At human gates this route refuses keys with 403 byoa_key_not_allowed.
   Keys need reviews.approve on the explicit gate decision route.
   This also applies after a push leaves the gate open with a newer head. A comment command
   or native review request cannot decide the gate. When the pinned workflow omits AnotherRound,
   even a person's POST returns 409 review_run_at_gate. The refusal points to the gate's
   available decisions and no work is queued. */
interface ReviewRoundRequest { steerPrompt?: string /* at most 4,000 characters */ }

interface ReviewPollingDto {
  enabled: boolean /* the timer; a manual poll works either way */
  intervalSeconds: number /* at least 30 */
  commandPrefix: string /* '/antiphon' */
  repos: { repo: string; host: ReviewHost; baseBranches: string[] /* empty = all */; includeDrafts: boolean
           skipLabels: string[] /* default ['antiphon:skip'] */; requireLabel: string | null }[]
  running: boolean /* a pass is running now */
  lastPass: ReviewPollingPassDto | null /* in memory: null until the first pass since the server started */
}

interface ReviewPollingPassDto {
  trigger: 'timer' | 'manual'; startedAt: string; finishedAt: string
  ok: boolean /* no repo reported an error */
  repos: { repo: string; openPullRequests: number; runsStarted: number; runsRefreshed: number; commandsHandled: number
           error: string | null /* the last error the pass hit for this repo: rate limit, 403, network */ }[]
}

interface WorkflowValidationDto {
  valid: boolean
  diagnostics: {
    severity: 'Error' | 'Warning'; code: string; message: string; nodeIds: string[]
    field?: string
    edge: { from: string; to: string; index: number /* zero-based in the submitted edge list */ } | null
  }[]
}

type PolicySource = 'InstanceOverride' | 'RepoRule' | 'WorkflowRevision' | 'StepDefault'
type PolicyValue<T> = { value: T; source: PolicySource }
interface WorkflowPolicyDto {
  runId: string; revisionId: string | null; name: string; hash: string
  nodes: {
    nodeId: string
    onFailure: PolicyValue<'stop' | 'continue'> | null
    gatesOff: PolicyValue<boolean> | null
    chain: PolicyValue<string> | null
  }[]
}

// POST /api/review-runs/resolve: what the "New review" text is, and how it was read.
interface ReviewIntakeStepDto { name: string; outcome: 'Matched' | 'NoMatch' | 'Failed' | 'Info'; detail: string }
interface ReviewIntakeLocalDto { folder: string; branch: string /* the short commit on a detached HEAD */; compareTo: string /* origin's default branch, e.g. origin/master */
  ahead: number; behind: number; uncommittedFiles: number }
interface ReviewIntakeAiDto { model: string; reason: string; confidence: 'High' | 'Medium' | 'Low'; costUsd: number }
interface ReviewIntakeCandidateDto { text: string /* canonical input that resolves by pattern when sent again: owner/repo#612, repo@branch */; label: string; reason: string }
interface ReviewIntakeResolutionDto {
  status: ReviewIntakeStatus
  source: ReviewIntakeSource
  kind: ReviewIntakeKind /* when Ambiguous: the candidates' kind when they all share one, else Unknown */
  request: CreateReviewRunRequest | null /* exactly what to POST to /api/review-runs; null unless Resolved */
  repo: string | null /* set whenever it was parsed or picked, also when Unresolved: a link whose PR was not found, a local repo with nothing ahead */
  prNumber: number | null /* likewise */
  hostUrl: string | null /* the web root: https://github.com, or the Enterprise Server URL */
  enterprise: boolean /* a configured GitHub host other than github.com */
  title: string | null
  titleSource: ReviewIntakeTitleSource /* Ai and HeadCommit titles are also in request.title; a PR title is not */
  authorLogin: string | null /* a pull request's author; null for a local folder */
  state: 'Open' | 'Draft' | 'Merged' | 'Closed' | null
  baseRef: string | null /* a local folder: the same as local.compareTo */
  headRef: string | null /* a local folder: the same as local.branch */
  local: ReviewIntakeLocalDto | null
  ai: ReviewIntakeAiDto | null /* set when a model read the text (source Ai) */
  titleAi: ReviewIntakeAiDto | null /* set when a model wrote the title (titleSource Ai); its confidence is always Medium */
  existingRunId: string | null /* information only: a run already exists for the same repo and PR, or the same local repo and head commit. Resolve never refuses because of it, and POST /api/review-runs behaves as before. */
  steps: ReviewIntakeStepDto[] /* "how we read it", in order */
  problem: string | null /* why, when Unresolved; a warning when Resolved (closed PR, uncommitted files) */
  candidates: ReviewIntakeCandidateDto[] /* when Ambiguous; else empty */
}
// GitHub #227: one reason a gate or approval waits for a person. A check reason (`check X requires a human`,
// `high-severity check X was marked unverified ...`) carries the check's id, title and severity from the run's selection.
// The same list is on the run's `openGate.reasonDetails` (runs list and detail) and, for the needs-human-approval and gate
// executions, on `nodes[].reasonDetails`; a gate stored before #227 gives its text reasons with the ids found by pattern.
interface GateReason { kind: 'check-requires-human' | 'check-unverified' | 'text' | 'disputed-finding'; text: string; checkId?: string; title?: string; severity?: string; findingKey?: string; settled?: string; settledBy?: string; settledAt?: string }
```

GitHub #228: a `DisputedFindings` gate lists each escalated dispute as a `disputed-finding` reason, with the finding's
`findingKey`, check, title and severity. `Approve` dismisses a finding or clears a blocker with NotABlocker, using the
dispute's reason. `AnotherRound` reopens it. `Close` leaves it disputed without another adjudication. The PR author may
decide only if the repo allows it. GitHub #336 added `GateDecisionRequest.findings` (for example,
`{ "F5": "Approve", "F10": "AnotherRound" }`). The `decision` default covers the remaining choices. An unlisted key
or a nonempty map on another kind of gate returns 422. Both defaults and overrides apply only while the reason is
unsettled and the finding is still `Disputed`. A later dispute needs its own escalation.

When a finding leaves `Disputed` elsewhere, its reason records the new status in lower case (`settled`), the actor
(`settledBy`) and the time (`settledAt`). Page, ask and command responses update the gate immediately. Thread sync
records host resolutions and author decisions. A manual check, reconcile or workflow check saves the gate with
the verdict, using the bot login and the finding's transition time. Only a full reconciliation can mark a missing
finding `removed`. A decision on the gate sets `settled` to `upheld`, `kept` or `closed`. Once
every listed finding is settled the gate closes by itself (`status` `Done`, no `decision`) with the text reason
`superseded: every disputed finding on it was settled`.

`NodeExecutionDto.decision` (GH-61) is additive and may be absent or `null`. The server reads it by
shape from the stored output of a Decision execution: a `changeKind` with the six scores and
categories, or `candidates` with the checks marked selected. Other kinds, rows with no output and
mistyped output read `null`, so older executions render as before.

`NodeExecutionDto.approval` (GitHub #117) is additive and may be absent or `null`. It is
`{ rationale: string | null, facts: { key, values: string[], source }[] | null, factNotes: string[] | null }`,
read by shape from a Code execution's stored output: `needs-human-approval` stores the rationale
(when it answered `no` and a template is configured) and the facts it read (`source` is `path`,
`change-ticket`, `static` or a registered facts source); `bot-approve` stores the rationale its
approval carried. `factNotes` names a facts source that failed. Other executions and older rows read
`null`. The rationale is the value reserved for the `{{approval.rationale}}` summary slot (GitHub #114,
not built).

`NodeExecutionDto.prompt` (GH-63) is additive and may be absent or `null`. The server reads the
stored `PromptOutput` of a Prompt execution: only the parsed values and per-call metadata are stored,
never the prompt, the input data or the raw response, so the run view's inspector has no raw view. A
failed or failed-continued Prompt carries `failureReason` even without stored output. Other kinds,
and rows that did not fail and have no readable output, read `null`.

`NodeExecutionDto.summaryTruncated` and `summaryLength` (GH-61 S-PAY) are additive and may be absent.
When the summary body (the summary without the appended warning block) is over 4,096 UTF-8 bytes,
`summary` carries only its first 1,024 characters, cut without splitting a surrogate pair or a CRLF
pair, `summaryTruncated` is true and `summaryLength` is the body length in Unicode scalars, the
offset unit of `GET /api/review-runs/{id}/executions/{executionId}/summary`. Clients page the rest
from that route and stop at `summaryLength`. Shorter summaries and route failures (a failed
execution ending in the `No edge leaves …` line) are sent whole with `summaryTruncated` false and
`summaryLength` null.

`NodeExecutionDto.warnings` is additive and may be absent or `null`. Executions created
before the warnings migration keep their literal summaries. New executions with a refused
commit status also include its warning lines in `summary` for already-open clients.
Updated clients render the structured list and remove its matching legacy block from the
displayed summary.

`20261128054109_AddReviewNodeExecutionWarnings` adds a nullable PostgreSQL `text[]`
column with a five-second lock acquisition timeout. Before activating the migration,
take a fresh PostgreSQL snapshot and confirm that it restores successfully in a scratch
database. GH-56's `20261127142459_EnforceOneOpenReviewRunPerPullRequest` and Family B's
`20261127134154_TrackChannelProviderAnswersAndOperatorNotifications` sort before this
migration. If either lands afterward, regenerate its EF designer and the model snapshot
against the integrated model before landing.

The `Publish` node accepts `params.inputs` as an array of case-sensitive producer node IDs. An
explicit list requires one `CollateFindings` and one `VerifyFindings` producer and accepts one
`Categorise` and one `SelectChecks` producer each. `params.summaryTemplate` is an optional string
with bounded, named slots. Validation uses `invalid-input`, `unavailable-input`, or
`invalid-summary-template` with the affected Publish node and its `field`. Publish
requires a `Code` node. Other kinds using `run: Publish` receive `invalid-publish-kind`
on the `kind` field. See the
[worked Publish example](getting-started.md#configuring-the-pr-review-summary).

## Routes

| Method | Route | Body / query | Returns |
|---|---|---|---|
| GET | `/api/review-runs` | `?status=&active=&repo=&stage=&q=&gate=&author=&groupBy=`. GitHub #280: `q` is a review list query (qualifiers such as `author:`, `label:`, `waiting:`, `blocker:>0`, with `OR`, parentheses, `-` negation and free text over the title, branch, repo, author and PR number; [queue-filters.md](queue-filters.md)); one that does not read is a 400 `invalid_query` naming what is wrong and where, and with `active=true` `finished` counts the finished runs it matches. GitHub #236: `author` is a PR author's login (exact, case-insensitive, a leading `@` dropped) or `me` for the viewer. `status` (GitHub #116) is one status or a list, comma-separated (`status=Queued,Running`) or repeated; any unknown status is a 422. `active=true` leaves finished runs out in the query, before anything is loaded: `Merged`, `Closed` (closed dry runs included), and `Failed` once its last update is more than `Review:RunsList:FailedActiveDays` (7) days old. Any other `active` value than `true` or `false` is a 422. | `{ items: ReviewRunSummaryDto[], total, activeOnly, finished, finishedHidden, failedActiveDays }`, newest update first. `finished` counts the finished runs that match the other filters (one count query); with `active=true` they are left out and `finishedHidden` is that count, otherwise 0. GitHub #226: each item's `openGate` carries `assigneeLogin` (who claimed the gate, null when unclaimed) and `addressedTo` (the logins its open ask is addressed to), for the runs page sections; GitHub #287: and `teamKey`, the team the gate waits on, which the owner chips show once, highlighted. GitHub #165: optional query `eval`, `suite`, `case` and `variant`: only the eval case runs with those labels. GitHub #283: each item carries `checks` (the required checks on its head, when read) and `clean`; the `q` qualifiers `checks:` and `clean:` filter by them. GitHub #281: each item carries `sections`, the keys of the viewer's sections whose query matches it, in section order; `groupBy=sections` adds `groups: [{ key, name, kind, team, order, collapsed, hidden, runIds }]`, the runs placed in the viewer's sections ([queue-sections.md](queue-sections.md)); any other `groupBy` is a 400. GitHub #285: the built-in sections add other owner teams (`other-team` groups), awaiting fixes, running, queued, failed, evals and dry runs, and finished; a failed run carries `failureReason` (the failed node and the first line of what it reported); the `q` qualifiers `kind:` (`live`, `eval`, `dry-run`) and `waiting:@org/team` filter the same way. |
| GET | `/api/review-runs/kpis` | | `ReviewKpisDto` |
| GET | `/api/review-runs/credential-profiles` | | GitHub #157. `ReviewCredentialProfileDto[]`: `Default` and each `Review:Credentials:Profiles` entry (and any name still on recorded executions) with `allowedRepos`, `spendCapUsd`, `spendCapDays`, `fallbackToDefault`, `costUsd` (all node executions under it), `windowCostUsd` (in the cap window), tokens, `executions` and `capReached`. No key or key name is returned. Instance-wide access (profiles are admin configuration). GitHub #158: `keys` lists each key the profile names (`slot`, `source` `file`/`config`/`stored`/`inline`, `fingerprint` with `last4` and `sha256Prefix`, `lastChangedAt`, `readAt`, `problem`), never the value. GitHub #303: `notifyAtPercent` (empty when none), `notifyAtUsd` and `notify` (`channel`, `users`) are the profile's cap warnings and targets. |
| GET | `/api/admin/credentials` | | GitHub #158. `ReviewCredentialKeyDto[]`: every key the credential profiles name, plus the providers' own configuration keys calls have read (`own:<id>`), read now, with fingerprint (last 4 characters and SHA-256 prefix) and last-changed time; never a value. Instance administrator only (instance-wide access, on `Review:WorkflowEditors` when set, not a BYOA key): otherwise 403 `review_admin_required`. |
| POST | `/api/admin/credentials/reload` | No body | GitHub #158. Drops the cached key files, reloads every configuration source and reads every key now, logging each change with its fingerprint; returns the same list as `GET /api/admin/credentials`. Calls and CLI processes already started keep their key; the next ones use the new key. Instance administrator only (403 `review_admin_required`). |
| GET | `/api/credentials` | | GitHub #159. `StoredCredentialDto[]`: the signed-in person's and their teams' stored LLM credentials (an instance administrator sees all), metadata only: `id`, `profile` (`cred:<id>`, the credential profile to select it by), `name`, `ownerKind` (`user`/`team`), `owner`, `provider`, `baseUrl`, `allowedRepos`, `allowedProviders`, `allowedBaseUrls`, `expiresAt`, `spendCapUsd`, `spendCapDays`, `ownerRunsOnly`, `fingerprint` (`last4`, `sha256Prefix`), `keyWrapper`, `status` (`active`/`expired`/`revoked`), `createdAt`, `createdBy`, `lastRotatedAt`, `lastUsedAt`, `lastTestedAt`, `revokedAt`, `revokedBy`, `spentUsd`, `windowSpentUsd`, `executions`, `canManage`, `canRevoke`. Never a value. Not open to BYOA keys. `Cache-Control: no-store`. |
| POST | `/api/credentials` | `{ name, value, provider?, ownerTeam?, baseUrl?, allowedRepos?, allowedProviders?, allowedBaseUrls?, expiresAt?, spendCapUsd?, spendCapDays?, ownerRunsOnly? }` | GitHub #159. 201 `StoredCredentialDto`. The value is write-only: sealed with AES-GCM under its own data key, wrapped by the master key (`Review:Credentials:Store:KeyWrapper`), never returned or logged. `ownerTeam` must be a team the person is in (403 `llm_credential_team_required`). 422 for a missing name or value, a value with a line break, a bad URL, a past expiry or `ownerRunsOnly` on a team credential; 409 `llm_credential_limit` past `MaxPerOwner`; 503 `llm_credential_protection_unavailable` when the master key is not available; 403 `llm_credential_store_disabled` when the store is off. |
| GET | `/api/credentials/{id}` | | GitHub #159. One `StoredCredentialDto`; 404 for a credential the viewer neither owns nor administers. |
| PATCH | `/api/credentials/{id}` | `{ name?, value?, baseUrl?, allowedRepos?, allowedProviders?, allowedBaseUrls?, expiresAt?, clearExpiresAt?, spendCapUsd?, spendCapDays?, clearSpendCap?, ownerRunsOnly? }` | GitHub #159. `value` rotates the credential (a new data key and fingerprint); the other members replace that part of the scope. The next model call in this server uses the change; a call already sent keeps its key. Owner or team member only (403 `llm_credential_owner_required`); 409 `llm_credential_revoked` for a revoked credential. |
| DELETE | `/api/credentials/{id}` | | GitHub #159. Revokes it: the ciphertext and wrapped data key are erased and the next call under it fails with the reason. Owner, team member or instance administrator. Returns the revoked `StoredCredentialDto`. |
| POST | `/api/credentials/{id}/test` | `{ provider? }` | GitHub #159. One cheap completion ("reply OK") through an HTTP completion provider (`openai-chat`, `anthropic-messages`) under the credential: `{ ok, provider, model, latencyMs, failureKind, statusCode, message, remainingThisHour }`, never the value. At most `Review:Credentials:Store:TestCallsPerHour` per credential (429 `llm_credential_test_rate_limited` with `Retry-After`). Owner or team member only. |
| GET | `/api/credentials/{id}/events` | `?limit=` | GitHub #159. The audit trail, newest first: `{ id, action (created, rotated, updated, used, tested, revoked, rewrapped), actor, runId, detail, createdAt }`; one `used` event per run that used it. Fingerprints only. |
| POST | `/api/admin/credentials/rewrap` | No body | GitHub #159. Master-key rotation: every active stored credential's data key is unwrapped and wrapped again under the current master key (`Review:Credentials:Store:KeyWrapper`, `MasterKeyFile`, with older files in `PreviousMasterKeyFiles`); ciphertexts and secrets are unchanged. `{ keyWrapper, rewrapped, skipped, problems }`. Instance administrator only (403 `review_admin_required`). |
| POST | `/api/review-runs` | `{ host, repo, prNumber?, baseSha?, headSha?, title?, dryRun?, workflowRevisionId?, cliProfile?, modelCache?, workflowOverlay?, newRun?, enableChecks? }`. GitHub #209: a run of the same repo, PR and head SHA that is open or finished with a posted outcome (a live run that did not fail; a dry run whose writes were published or promoted; for a new dry run, any earlier dry run that did not fail) refuses a second one with 409 `review_run_exists_for_head` and `existingRunId`, `existingStatus`, `existingDryRun`, `existingOutcome`, `headSha`; `newRun: true` starts it anyway (never a second live run beside the PR's open run, which still comes back with `existing: true`). Eval case runs are exempt; polling, Kafka, schedule and layer re-merge intake get the earlier run back with `existing: true`, a comment command replies that no review started. (manual intake through `ICodeHost`). `dryRun: true` (GitHub #88) starts a dry run: it reads the PR and sends nothing to the code host, keeping each write in `dryRunWrites` (see [Dry runs](getting-started.md#dry-runs-review-without-posting)); a BYOA key needs only `reviews.dryrun` for it. A repo whose `Review:Policy` sets `DryRun` makes every run a dry run. `workflowRevisionId` (GitHub #69) pins the run to that saved revision, which must be an instance or system revision or one saved for this repository; otherwise 422. `modelCache` (GitHub #118: `use`, `refresh` or `bypass`) is how this run uses an active model-call cache (`Review:ModelCache:Mode`); any other value is a 422 on `modelCache`. `GitHub` needs `prNumber`. `Local` needs `baseSha` (any ref); `headSha` defaults to `HEAD`. The title defaults to the PR or commit title. `cliProfile` (GitHub #120: `claude-code` or `codex`) runs this run's reviewers on that CLI profile on the `cli` transport, ahead of the group, repo and instance profiles. An unknown profile, or one that cannot stay read-only (`grok`), is a 422 on `cliProfile`. `credentialProfile` (GitHub #157) names a `Review:Credentials:Profiles` entry whose key, base URL and headers every model call of the run uses (decision and completion providers, CLI and delegated reviewers); without it the trigger source's profile (`Review:Credentials:Triggers`), then `Review:Policy:Repos:<repo>:CredentialProfile`, then `Review:Policy:CredentialProfile`, then `Default` (each provider's own key) applies. A profile that is not configured, or whose `AllowedRepos` leave this repo out, is a 422 on `credentialProfile`. The run and each execution in `nodes[]` carry `credentialProfile` (null is `Default`). `policyOverrides` (GitHub #160) is the run's own policy layer in the shape of `Review:Policy` (camelCase), for example `{ "post": [{ "round": 1, "minConfidence": 0.4 }], "approval": { "blockMinConfidence": 0.5 } }`, merged by key over the instance, org, team, workflow graph and repo file (`.antiphon/review/policy.yaml` at the base SHA) layers; the effective policy and its hash are stamped on the run (`GET /api/review-runs/{id}/policy`), and a run with any layer above the instance reads that stamp for its whole life. An unknown key, a bad value or a value outside an instance guard is a 400 `review_policy_rejected`; lowering an approval or human gate without being a review policy administrator is a 403 `review_policy_admin_required`. Dry runs take it too. GitHub #210: `enableChecks` (check ids, at most 50) makes each named check `active` for this run alone, whatever its status (shadow, candidate, retired), so one PR can try a check without editing a layer; selection still applies its triggers and `applies` question. It needs `dryRun: true` (422 on `enableChecks` otherwise); an id the catalogue lacks is a problem on the select step, and the select summary names each enabled check (`run enables X (was shadow)`). | `ReviewRunDetailDto`: 201 for a new run; 200 with `existing: true` when the pull request already has an open (not `Closed`) run, which is returned unchanged. A dry run is never the open run: it neither returns nor blocks one. One open run per repository identity and PR number is a unique index (GH-56); only an explicit close (or the PR closing on GitHub) lets the next intake start a new run. 403 `review_run_repo_scope` without a grant, before any lookup. GitHub #179: `policyOverrides` outside a guard of the instance or any layer (a bundle's `layer.yaml` `guards.policy`) is 400 naming the guard and the layer that set it; a `workflowRevisionId` whose graph drops a node a guard locks is 400 `review_guard_rejected`. GitHub #81 follow-up: `workflowOverlay` is the run layer's `workflow.yaml` overlay (YAML text, `extends: pr-review` plus operations), applied last in the overlay stack (after the org, team, facet and repo bundles) under every layer's guards; it needs policy admin rights (403 `review_workflow_overlay_forbidden`), with `workflowRevisionId` it is 422, and an overlay that does not apply is 422 naming its conflicts. Every node an applied overlay skipped is in `configBundles.skippedNodes` (`node`, `layer`, `next`). |
| POST | `/api/review-runs/resolve` | `{ text }`: what was typed into "New review". | `ReviewIntakeResolutionDto` (200). Creates nothing. Requires instance-wide access. Read in order: (1) a pull request link under a configured GitHub host's web root (trailing `/files`, `/commits`, a query and a fragment are ignored), `owner/repo#N`, or `repo#N` when one known repo has that name, then the PR is read through its code host; (2) a full path inside a repo of `Review:CodeHosts:Repos` or one of its worktrees, that repo's name, or `repo@branch`, compared with origin's default branch; (3) anything else goes to the `Review:Intake:Chain` model, whose pick is accepted only for a repo it was offered and then read as in (1) or (2). A missing PR, a path outside every configured repo, a branch with nothing ahead, no model or a failed model call is `Unresolved` with `problem` set, never an error. 422 with `errors.text` when the text is empty or longer than 4,000 characters. |
| POST | `/api/review-runs/demo` | | `{ items: ReviewRunSummaryDto[], total }`. Requires instance-wide review access. Seeds about 10 realistic runs when `Review:DemoSeedEnabled` is true (on in Development); otherwise 404, which the UI uses to hide "Load demo data". The executor never picks up demo runs. |
| GET | `/api/review-runs/{id}` | | `ReviewRunDetailDto`. GitHub #201: a one-shot (`cli`) or `api` reviewer execution carries `activity` (`turns`, `toolCalls`, `tools` per tool name, summed over its attempts), and the run carries `reviewerActivity` (`calls`, `turns`, `toolCalls`, `tools`, `turnsWarnAt`, and per call `{ executionId, group, iteration, turns, toolCalls, tools, fileReads, readsOutsidePack, filesOutsidePack, cap, flagged, transcriptUrl }`; reads from the context ledger, null without retained transcripts; null when no reviewer call counted any). GitHub #172 follow-up: the run carries `contextMetrics`, one per iteration from its collate, whoever started the run: `{ iteration, planMode (rules, model or off), groups, packTokens, sharedPlanTokens, extraPlanTokens (the shared section times the groups), cacheReadTokens, cacheWriteTokens, prefixTokens, prefixHitTokens, readsRecorded, reads, heldReads, missedReads, openedSkipped, readsAvoided }`; empty when no collate recorded them. GitHub #295: the run carries `diffCoverage`, the latest iteration's from its collate: `{ iteration, changed, whole (whole in a reviewer's pack: the shared diff or a group's share), headersOnly, opened (by a reviewer), unseen (neither), productionUnseen, unseenProduction (the first 50 paths), skipped: [{ step, capKey, files, cap, paths }], noDiffText, noDiffTextPaths, diffSource, findingsWithoutDiff }` (the files the capped file-conventions and regex steps did not check; GitHub #296: the changed files the diff has no text for, the source read when the host refused the diff, and the findings on those files); null when the packs carried no shared diff. A context-plan execution's `contextPlan` carries `budget` (`sharedTokenBudget`, `runTokenBudget`, `groups`, `prefixHitRate`, `prefixHitSamples`, `expectedWrites`, `tokens`). GitHub #210: `shadowFindings` (`iteration`, `group`, `checkId`, `severity`, `confidence`, `filePath`, `line`, `inDiff`, `anchor`, `title`, `body`, `suggestion`, `note`) and `shadowChecks` (`iteration`, `group`, `checkId`, `status`, `detail`) are what the shadow checks' reviewers reported, apart from the run's findings: never posted and never counted toward approval, blocking or a gate; empty when no shadow check was reviewed. GitHub #327: `diffCoverage` (the latest collate's, null when none) adds `outlined`, `groups` (`groupKey`, `whole`, `opened`, `relevant`, `relevantUnseen`, `unseenPaths`, `packTokens`, `shardTokens`), `diffBudgetTokens`, `diffTokens`, `packTier` and `changedTokens`, and `unseenProduction` lists every production file no reviewer saw (up to 3,000). |
| GET | `/api/review-runs/{id}/policy` | | GitHub #160. `ReviewRunPolicyDto`: the effective review policy stamped on the run at intake: `stamped` (false for a run from before #160, which shows the instance policy it reads), `hash` (SHA-256 of the merged policy), `source`, `policy` (the merged tree in the shape of `Review:Policy`, camelCase), `values` (each value with its `path`, for example `post[round=1].minConfidence`, its `source` layer `default`, `instance`, `org`, `team`, `graph`, `repo` or `run`, and `detail`), `layers` (each layer considered, its revision and whether it was applied) and `warnings` (a layer left out, and why). GitHub #197: a layer from a named `policyPaths` entry (repo file or bundle `policy.yaml`) carries `label` (`name`, `reason`, `ref`) on its `layers` row and on each value it set. GitHub #196: `riskTier` (absent when no risk tier is declared): the tier the change was put in (`tier`, `rank`, `label` with its name, reason and ref, `decidedBy` `paths`, `default`, `label` or `fact`, `files` that put the change in it and `fileCount`, `mix` for a mixed change, `change` when a PR label or path fact raised or lowered it, the `declarations` considered, `guarded`, `applied` and `effect`); a value its policy block set has the source `tier`. |
| GET | `/api/review-runs/{id}/config` | | GitHub #178. `ReviewEffectiveConfigDto` (`mode: "run"`): the effective review configuration the run used, read from its stamp (the layer bundles at the stamped commits, the repo layer at the stamped base, its workflow revision and policy stamp), so it does not move when the layers do. `layers` (system, instance, each org/team/facet bundle with repo, path, commit, link and why it applies, the repo layer at the base SHA, the run's own overrides); `checks` (each resolved check with `action` `default`, `added`, `replaced`, `patched` or `disabled`, the `layer` whose definition the run reads and the one it `replaced`, its file and `link`, `patchedBy`, `fields` with the layer that set each (severity, status, requiresHuman, model, triggers, prompt) and `lock`); `prompts` (the reviewer brief with a neutral run identity, the reviewer instructions, every check prompt and the state templates: full `text` and `segments`, each with the `layer` that wrote it, `patchedBy` and `setBy`, the patch records and `lock`); `workflow` (every node with `change` `default`, `added`, `inserted`, `replaced`, `overridden`, `set`, `skipped` or `removed` and the `layer` that did it, edges, the overlays' notes); `models` (per check the tier, chain or profile and the `rule` (`check`, `folder`, `category`, `severity`) with its key and the layer that set it, the routing rules with their layers, and the run's reviewer groups); `policy` (as `GET /api/review-runs/{id}/policy`); `items` and `drift` (the lock state of every override, GitHub #177); `hashes` (one per kind over the resolved values, and `configHash`), `recordedConfigHash` and `recordedKinds` (the layer-input hashes the stamp records), `workflowHash`, `policyHash` and `problems`. Reviews read access. GitHub #179: `guards` `{ rules, decisions }`: every guard in force with the layer that set it, and every change a guard refused (or model route it raised, or change of the PR it would refuse once merged) with the guard, the layer that set it and the layer that tried; check and node rows carry `guard`, a raised model row `guard`. |
| GET | `/api/review-runs/{id}/config/repo-lock` | | CARD-2338. The repo root's `sources.lock` as Antiphon writes it for the run, as a download (`application/yaml`, attachment `sources.lock`): built at the run's exact base against the org, team and facet bundles its stamp records, in order, each read again at its stamped commit and checked against its stamped hash. The file and the headers `X-Antiphon-Repo-Lock-Base` and `X-Antiphon-Repo-Lock-Context` name the base and the context (the ordered layer identities below the root). Read only: nothing is written to the code host and no repo is registered or polled. The repository owner commits the bytes as `.antiphon/review/sources.lock`. A run the viewer cannot read gets the same refusal as `GET /api/review-runs/{id}/config`. 409 `review_repo_lock_unavailable` (no layer stamp, no full base, a host that reads no files), `review_repo_lock_candidate` (candidate bundles or files), `review_repo_lock_inputs` (a candidate, unavailable or changed layer pin, or a repo root that reads differently from the stamp), `review_repo_lock_incomplete` (a keyed file that does not read), `review_repo_lock_drifted` (an override drifted under a touched part or in conflict), `review_repo_lock_current` or `review_repo_lock_nothing` (no eligible change). Reviews read access. |
| GET | `/api/review-checks/{id}` | `?runId=` | GitHub #202. `ReviewCheckDetailDto`: one check by id, so a check id in a PR comment, a gate reason or a finding resolves: `title`, `category`, `severity`, `status`, `requiresHuman`, `flags`, `triggers`, `relatedFiles`, `model` (the tier, chain or profile and the rule that chose it; `route` is the run's model row) and `purpose` (one line: its `@humans` text, else its selector); its source: `layer` (the layer whose definition is read) and `layerKind` (`system`, `instance`, `org`, `team`, `facet`, `repo`), `action`, `source`, `file` and `link`, `commit` and `commitLink` (the layer's commit; the built-in layer's is the server build), `promptHash` (the content hash), `derivedFrom`, `replaced`, `patchedBy`, `fields` (each with the layer that set it), `lock`, `guard`; its full text (`sections` by audience and name: Selector, Prompt, Do not flag, Examples, and `text`); `recentRuns` (newest first: the live runs in the viewer's scope over the last 90 days where the select step weighed it or it raised findings, with whether it was selected, the select reason and its findings) and `stats` (`runsSelected`, `runsWithFindings`, `findingRate`, `findings`, `dismissed`, `disputed`, `dismissalRate`; GitHub #335: `reactionsPositive`, `reactionsNegative`, `reactionPrecision`). `from` is `run` (read from a run's stamped configuration: `runId`, else the newest live run in scope that used it, for a check only a layer bundle or a repo defines) or `instance` (the instance catalogue: built-in, instance and pinned sources). GitHub #366: recent runs and every rate count live runs only, as commands and polling take them (#359); eval case runs and dry runs, whose variant or `enableChecks` may force a check's status, are counted apart in `stats.evalRuns` and give the definition only when no live run in the window used the check. `configRunKind` says which: `live`, `eval` or `dry-run` (null for the instance catalogue). With `runId`, `run` is the check on that run: `selected`, `trigger`, `probability` (the selector's answer), `reason`, `result` (`pass`, `finding`, `n/a`, `unverified`, `not selected`) with its detail, and the findings it raised there. Read access follows the run rules: a run the viewer cannot read, or a repo-layer check of a repo it cannot read, is 404. The page for a person is `/review-checks/{id}?run={runId}`. Reviews read access. |
| GET | `/api/review-policy/layers` | | GitHub #160. `ReviewPolicyLayerDto[]`: every stored policy layer that is not deleted: `scope` (`org`, `team` or `graph`), `key` (the owner, `org/team`, or a workflow name or revision id), `revision`, `policy`, `updatedBy`, `updatedAt`, `reason`, `deleted`; GitHub #160 follow-up: `bundle` (`repo`, `path`, `baseRef`, `note`) when `Review:Layers:PolicyEdits` is `pull-request` and the layer's org or team bundle owns it (runs read that file, not the stored copy). |
| GET | `/api/review-policy/layers/{scope}/{key}` | | GitHub #160. One `ReviewPolicyLayerDto` (a deleted one too); 404 when it was never written. A team key's slash is encoded (`acme%2Fpayments`). |
| PUT | `/api/review-policy/layers/{scope}/{key}` | `{ policy, reason? }` | GitHub #160. Writes the layer's whole policy as its next revision; the next run applies it, with no restart. `policy` has the shape of `Review:Policy` (camelCase) and merges by key over the layers below it: `post` rows by `round`, `simpleChange` by `id`, `shippedSources` by `sourceRepo`, other lists replace; `{ "$replace": [...] }`, `{ "$merge": [...] }` or `{ "$mode": "replace" or "merge", "items": [...] }` says so on a list, and `"$delete": true` drops a keyed row. 400 `review_policy_rejected` for an unknown key, a bad value, `credentialProfile`, or a value outside an instance guard (`Review:Policy:Guards`: `Path` with `Locked`, `Min`, `Max`, `MinSeverity`, `MaxSeverity` (GitHub #196, a severity such as `approval.blockAtLeast`), `RaiseOnly` or `LowerOnly`), naming the path and the guard. Org and graph layers need a review policy administrator (instance-wide access, on `Review:WorkflowEditors` when set, not a BYOA key); a team's members may write its layer but not lower an approval or human gate (403 `review_policy_admin_required`). GitHub #179: a team or graph layer is also checked against the org bundle's `policy.yaml` and its `layer.yaml` `guards.policy`; a value outside one is 400 `review_policy_rejected` naming the guard and the layer that set it. GitHub #160 follow-up: with `Review:Layers:PolicyEdits` `pull-request`, an org or team layer whose bundle is configured is written to the bundle instead: after the same checks a pull request is opened on the bundle repo setting the `policy:` section of its `policy.yaml` (other sections kept), the revision is stored as the editor's copy (who, when, why, with the pull request's link; runs do not read it), and the response's `bundle` names `repo`, `path`, `baseRef`, `bundleSha`, `pullRequestNumber`, `pullRequestUrl` and `branch` (no pull request when the file already holds the policy). 400 `review_policy_edit_no_host` when no code host can open a pull request on the bundle repo, `review_policy_edit_failed` when the file cannot be read or rewritten or the pull request fails. |
| DELETE | `/api/review-policy/layers/{scope}/{key}` | `?reason=` | GitHub #160. Deletes the layer as a tombstone revision, keeping its history; 204, or 404 when there is none. The same permission as `PUT`. |
| GET | `/api/review-policy/layers/{scope}/{key}/revisions` | | GitHub #160. Every revision of the layer, newest first: `revision`, `policy`, `updatedBy`, `updatedAt`, `reason`, `deleted`. |
| GET | `/api/review-policy/layers/{scope}/{key}/diff` | `?from=&to=` | GitHub #160. `[{ path, before, after }]`: the values that differ between two revisions (by default the latest and the one before it). |
| POST | `/api/review-policy/preview` | `{ repo, host?, team?, workflowName?, workflowRevisionId?, baseSha?, repoPolicyYaml?, changedPaths?, policyOverrides? }` | GitHub #160. The effective policy a run of `repo` would get, in the shape of `GET /api/review-runs/{id}/policy`: the instance policy, the org layer (the repo owner), the `team` layer (else the repo's layer team), the graph layers (`workflowName`, then `workflowRevisionId`), the repo file (`.antiphon/review/policy.yaml`: its `policy` section, then each `policyPaths` entry whose `match` globs match one of `changedPaths`) read at `baseSha` (instance-wide access) or given as `repoPolicyYaml`, and `policyOverrides`. Creates nothing; refused overrides answer as on `POST /api/review-runs`. GitHub #196: a `policyPaths` entry with `appliesWhen: all` applies only when every changed production file matches; the repo file's `riskTiers` (and the layered `riskTiers`) put `changedPaths` in a risk tier, returned as `riskTier`, whose policy block is a layer after the repo file. GitHub #260: the layer bundles a run would read (the org, team and facet bundles' `policy.yaml`, with their guards) are layers too, so this preview and `POST /api/review-config/preview` agree on every policy key and hash; each value names the layer that set it. Reading the bundles needs the config preview's access (instance-wide, or the repository); without it the bundles are skipped and `warnings` says the preview shows the default and instance layers only. Layer problems (no layer team, an unreadable bundle) are listed in `warnings`. |
| POST | `/api/review-config/preview` | `{ repo, host?, prNumber?, baseSha?, changedPaths?, team?, facets?, excludeFacets?, bundles?, workflowRevisionId?, policyOverrides?, repoPolicyYaml?, repositoryKey? }` | GitHub #178. The effective configuration a run of `repo` would get now, in the shape of `GET /api/review-runs/{id}/config` (`mode: "preview"`), without running or storing anything: the layers resolved as intake would (the `team` and `facets`/`excludeFacets` as a run's `layerSelection`, else the repo-to-team map and facet selectors over `changedPaths`; `bundles` are candidate layer refs as an eval variant's), the repo layer read at `baseSha` (with `prNumber` and no `baseSha` or `changedPaths`, the pull request's base and changed files are read from the code host; no repo layer without a base), the graph intake would pick (a named `workflowRevisionId`, a saved revision, or the effective default with the layers' overlays) and the policy with `policyOverrides`. `recordedConfigHash`/`recordedKinds` are what a run of the same repo, base and paths records, and `hashes` match its view kind by kind. Needs instance-wide access or a grant for the repo (403 `review_run_repo_scope`). Reviews read access. |
| POST | `/api/review-config/diff` | `{ left: { runId } or { preview: { ... } }, right: { runId } or { preview: { ... } } }` | GitHub #178. What differs between two effective configurations (two runs, two previews, or a run and a preview, for example before and after a team bundle change): `kinds` (each kind's hash on each side and whether it changed: checks, prompts, workflow, models, policy, layers), `changes` (each value `added`, `removed` or `changed`, by kind and key: a layer, a check, a prompt or one anchored section (`reviewer-brief#do-not-flag`), a workflow node, a check's model route, a policy path, a lock item), with the value and the layer that set it on each side, and `same`. Reviews read access. |
| GET | `/api/review-runs/{id}/prompts` | | GitHub #181. `ReviewFinalPromptsDto` (`mode: "run"`): the final prompt of every node that called a model, down to the text sent, read from the run's stored calls (GitHub #171: the first call of each execution, its `call-{id}-request`; a transport that keeps no call record shows its stored prompt (`source: "input"`), and a reviewer with neither is rebuilt from its stored pack as its transport builds it (`source: "reconstructed"`); GitHub #181 follow-up: an execution answered from the model cache (GitHub #118) made no call, so it shows the prompt of the call that first made the answer, read from its origin run (`source: "cache-hit"`, `cacheOrigin`: `key`, `cachedAt`, `runId`, `executionId`, `callId`, `nodeId`, `itemKey`, `iteration` and `promptFrom`: `origin-call`, `reconstructed` or `none`), and is listed even when that prompt cannot be read). Each prompt has `key` (`reviewer/<group>`, `<node>`), `parts` (`system`, `shared-prefix`, `group-tail`, `user-message`, `turns`; for a System One decision body (litellm and Jev dialects) `state`, `question` and `criteria`, each a decoded JSON field with `name` the question and `requestPath` a JSON pointer such as `/questions/reach/instructions`), each with its `text`, `cacheBreakpoint` (GitHub #162, #173), `tokens` (four characters a token) and `requestPath`, cut into `sections` that join to it byte for byte: `kind` (`built-in`, `instance`, `org`, `team`, `facet`, `repo`, `run`, `patch` (an anchored patch, GitHub #176), `template-variable` (built-in text with the run's values) or `generated` (the PR, the diff, the context plan, by the stored prompt spans)), `source`, `layer` and `setBy`, `anchor`, `patchedBy`, `target` (the prompt a change request on it changes), `file` and `link`, `commit` and `commitLink` (from GitHub #178's layer stack), `guard` (the lock on it) and `tokens`; `matchesRequest` (every part's sections join to the stored request's text at its `requestPath`), `requestUrl`, `usage` (the call's token split), `otherCalls` (later turns and fallbacks); `layers`, `configHash`, `changeRequests` (the run's prompt change requests) and `problems`. Reviews read access. |
| POST | `/api/review-config/prompts` | `{ preview: { repo, host?, prNumber?, baseSha?, changedPaths?, team?, facets?, excludeFacets?, bundles?, workflowRevisionId?, policyOverrides?, repoPolicyYaml?, repositoryKey? }, groups?: [{ key, checkIds, tier? }], runId? }` | GitHub #181. The final prompts a run of `preview.repo` would send now, in the shape of `GET /api/review-runs/{id}/prompts` (`mode: "preview"`, `source: "preview"`), without running or storing anything: the layers resolved as `POST /api/review-config/preview` resolves them, each reviewer group's prompt as its transport builds it (the api reviewer's system text and cached blocks, a CLI's prompt, a delegated seat's brief), with the text a run generates (the PR, the diff, the context plan) as one `generated` placeholder. The groups are `groups`, else `runId`'s latest groups, else every active check grouped as the group step groups them. Its sections match a run's at the same base, section by section. Needs instance-wide access or a grant for the repo (403 `review_run_repo_scope`). Reviews read access. |
| POST | `/api/review-config/prompts/diff` | `{ left: { runId } or { preview, groups?, groupsFromRun? }, right: { runId } or { preview, groups?, groupsFromRun? } }` | GitHub #181. What differs between two sets of final prompts (two runs, a run and a preview of the repo now, or the current configuration and a candidate: a preview with candidate `bundles`): `changes` (per prompt, each layer section by prompt and anchor (`reviewer-brief#do-not-flag`, `check:SEC-0001 check ...`) `added`, `removed` or `changed`, with its text hash and the layer that set it on each side; generated text and run values are left out), `texts` (each prompt's line diff with generated pieces and run values as placeholders) and `same`. Prompts pair by key, else in order. Reviews read access. |
| GET | `/api/review-prompt-changes` | `?runId=` or `?repo=owner/name` | GitHub #181. The prompt change requests recorded for a run or a repo, newest first (at most 50), each a `ReviewPromptChangeDto`: the request, `target` and `anchor`, `status` (`proposed`, `refused`, `failed`, `opened`), the `layerKind`, `layer` and `layerRepo` the change agent chose and `why`, the `filePath` and `patchText` (an anchored patch), `beforePrompt`, `afterPrompt` and `promptDiff` (the final prompt before and after), `guard` and `problem`, the agent's `model` and `costUsd`, and the `pullRequestNumber`, `pullRequestUrl`, `branch`, `evalVariant` and `evalId` once opened. Needs the run, or instance-wide access or a grant for the repo. Reviews read access. |
| GET | `/api/review-prompt-changes/{id}` | | GitHub #181. One prompt change request (`ReviewPromptChangeDto`). Needs instance-wide access or a grant for its repo. Reviews read access. |
| POST | `/api/review-prompt-changes` | `{ request, target, anchor?, runId? or preview?, promptKey?, layer?, groups? }` | GitHub #181. A change to a prompt (`target`: `reviewer-brief`, `reviewer`, `check:<id>`, `template:<name>`; `anchor`: the section picked) asked for in plain words, made on a run's prompts (`runId`: its repo, PR, base, team and groups, as the repo is now) or a preview. The change agent (`IReviewPromptChangeAgent`; by default the completion chain `Review:Layers:PromptChangeChain`, else `completions-deep`, the top tier) picks the layer it belongs in among those the viewer may write (`repo`: the reviewed repo's `.antiphon/review`, needs repo write access; `team`: the team bundle, needs team membership; `org`: the org bundle, needs a review policy administrator; `layer` asks for one) and writes the smallest change there as an anchored patch file (`prompts/request-<id8>.patch.md`). The patch is applied to a preview of the layers as if merged, so the guards decide (GitHub #179): a replace or remove of a locked section is recorded as `refused` with `guard` naming the guard and the layer that set it; a patch that does not apply is `failed`; otherwise `proposed` with the final prompt before and after (`promptKey`, else the first prompt holding the section), `promptDiff` and `changes`. Recorded either way; nothing is opened. 400 `review_layers_not_configured` without `Review:Layers` (a run reads patches only from layer bundles); 403 `review_prompt_change_forbidden` when the viewer may write no layer. Reviews write access. |
| POST | `/api/review-prompt-changes/{id}/confirm` | `{ evalSuite?, baseRef? }` | GitHub #181. Opens a proposed change as a pull request against the repo that owns its layer through the code host (`ICodeHost.OpenPullRequestAsync`: a branch `antiphon/prompt-change-<id12>` from `baseRef` or the default branch, the patch file, and the pull request), with the request, the layer and why, the patch and the final prompt before and after in its body; with `evalSuite`, a team or org change also gets an eval variant (GitHub #165, `prompt-change-<id8>`) reading that layer from the branch and an eval started on the suite. Records the pull request (`status: "opened"`). The same permission as the proposal is checked again (403); 409 `review_prompt_change_not_proposed` for a change that is not `proposed`; 400 `review_prompt_change_no_host` when the code host cannot open pull requests, `review_prompt_change_pr_failed` when opening failed. Reviews write access. |
| POST | `/api/review-learn/runs` | `{ findingId? or repo? }` | GitHub #191. A learn pass on request: the learn signals (GitHub #190, `ReviewLearnSignals`) of one finding (`findingId`: needs the run), of one repo (`repo`: needs instance-wide access or a grant), or of every repo (neither: a review policy administrator) that no proposal has taken yet, a person's correction replacing the classifier's reading, are grouped by check, path and repo (a standing instruction beyond the PR on its own, or `Review:Learn:MinDismissals` false positives / by design / wrong direction). For each group the learn agent (`IReviewLearnAgent`; by default the completion chain `Review:Learn:Chain`, else `completions-deep`, the top tier) proposes the smallest change: `do-not-flag` (a line on the check that posted the findings), `example` (its Examples section), `context-note` (a note in the check, or in the reviewer brief's `how-to-review` without a check), `severity` (the layer's `checks.patch.yaml`) or `new-check` (`checks/learn/<id>.md`, status `shadow`). Each is written on the narrowest layer covering the signals' scope (the repo's `.antiphon/review`, the team bundle for a team-scoped instruction; GitHub #204: or the wider `Review:Learn:TargetLayer` `team` or `org`, or the `TargetBundle` `{ layer, repo, path, branch }`, per repo with `RepoTargets`, which must be the bundle runs read for that layer, with the scope (`scope: { repos, teams, paths }`) in the file's front matter so only runs of that scope read it; a severity change cannot be scoped and fails there) as an anchored patch (`prompts/learn-<id8>.patch.md`, GitHub #176) carrying its provenance in the front matter (threads, classifier answers, model, chain, prompt version, eval), never a copied file, and checked against the layers as if merged. A change that would weaken a locked check (`lockChecks`), a `requiresHuman` check, or that a guard refuses (GitHub #179) is `refused`, naming the `guard`, and routed to a `LearnProposal` gate on the signals' run (`gateId`). The same normalised change in `Review:Learn:PromoteRepos` repos of a team (`PromoteTeams` teams) is proposed again on the team (org) layer (`promotedFrom`; the repo proposals become `promoted`). With `Review:Learn:OpenPullRequests` (default true, and GitHub #204 unless `Review:Learn:Eval:BeforePullRequest` holds them for the A/B in place) the new proposals are opened as one pull request per layer through the code host (as change by prompt opens its own: `ICodeHost.OpenPullRequestAsync`, branch `antiphon/learn-<run8>-<layer>-<n>`) with the files, the evidence threads and the A/B result, and wait for the eval gate (GitHub #192): `status` `awaiting-eval`, `evalResult` null. Returns `{ learnRunId, trigger, signals, groups, proposals: ReviewLearnProposalDto[], pullRequests, problems }`. 400 `review_layers_not_configured` without `Review:Layers`; 403 `review_learn_forbidden` for every repo without an administrator. Reviews write access. |
| POST | `/api/review-learn/suggestions` | `{ findingId, text }` (text at most 2,000 characters) | GitHub #372. A rule a person wrote on a finding (when its check should stay quiet) becomes a suggested change to that check in the run's repo; no model is asked. Needs the run. Returns the `ReviewLearnProposalDto` (trigger `suggested`): `proposed`, or `refused` when a guard protects the check. It is listed on the rule changes page and never merges without a person. The same rule again returns the open one. 400 `review_layers_not_configured` or `review_rule_change_text`. |
| GET | `/api/review-learn/proposals` | `?repo=&status=&learnRunId=` | GitHub #191. The newest learn proposals (at most 100), for a repo (proposed in it or promoted from it; instance-wide access or a grant) or every repo (instance-wide access), each a `ReviewLearnProposalDto`: `status` (`proposed`, `awaiting-eval`, `refused`, `failed`, `promoted`; GitHub #192: `evaluating`, `passed`, `merged`, `gated`, `approved`, `rejected`), `kind`, `layerKind`, `layer`, `layerRepo`, `filePath` and `patchText`, `target` and `anchor`, `normalizedKey`, `summary`, `why`, `guard`, `gateId`, `problem`, `signalIds`, `sourceThreads`, `provenance`, `model`, `promptVersion`, `costUsd`, `evalResult` and the A/B (`evalSuite`, `evalCases`, `evalBaselineId`, `evalCandidateId`, `evalVariant`, `evalEstimateUsd`, `evalCostUsd`, `evalStartedAt`, `evalCompletedAt`, `eval`), `promotedFrom`, `promotedToId` and the pull request; GitHub #204: `targetLayer` (the layer the file was written to when `Review:Learn:TargetLayer` or `TargetBundle` sends it above `layerKind`; its scope is in the file's `scope:` front matter), `autoMergeBlock` (why auto-merge never applies: it touches a locked or `requiresHuman` check, directly or indirectly) and `evalTable` (the A/B table as Markdown). Reviews read access. |
| GET | `/api/review-learn/proposals/{id}` | none | GitHub #204. One learn proposal (`ReviewLearnProposalDto`, as in the list) with its A/B table as Markdown (`evalTable`: the decision and why, a row per variant, a row per case; null until scored), so a proposal evaluated in place, with no pull request to carry the table, shows it in Antiphon. Instance-wide access or a grant on its repo; 404 otherwise. Reviews read access. |
| POST | `/api/review-learn/proposals/{id}/eval` | none | GitHub #192. The A/B eval gate on one learn proposal (`Review:Learn:Eval:Enabled`; off: 400 `review_learn_eval_off`). An `awaiting-eval` proposal (in its open pull request), or GitHub #204 a `proposed` one not yet in a pull request (`Review:Learn:Eval:BeforePullRequest`, or `OpenPullRequests` off), is started: each of its signals creates or updates the eval case of its PR in `Review:EvalSuitesPath/<Review:Learn:Eval:CaseSuite>` (default `learn`) by its classification (a wrong direction: a must-find on the problem naming the expected `direction` plus a `mustNotSuggest` on the rejected suggestion; a false positive or by design: a must-not-post; a standing instruction: a must-find with the instruction as its direction), an A/B suite `ab-<id8>` is written (the golden set `Review:Learn:Eval:GoldenSuite`, default `golden`, plus those cases), and, within the cost caps (the estimate, two variants at each case's mean earlier run cost or `CaseRunUsd`, against `MaxProposalUsd` and the UTC day's `MaxDailyUsd`; over a cap the A/B is refused and the proposal `gated`), two evals are started (GitHub #165): the current configuration and the named variant `learn-<id8>` whose runs read the proposal's file written into its layer (`files`), both with the model cache (`use`, GitHub #118); `status` `evaluating`. An `evaluating` proposal is scored once both evals are done: per variant must-find recall, must-not-post failures, noise, placement and cost, and per case the expectations that regressed or improved (`eval`, `evalResult`, `evalCostUsd`; the result is also written into the `provenance`). The table is posted on the proposal's pull request (and kept on the proposal, `evalTable`); with no existing must-find, must-not-post, must-not-suggest or direction regression, every new case passing and no signal read below `MinConfidence`, the proposal is `passed` (GitHub #204: a proposal evaluated in place gets its pull request now, on the target bundle's repo and branch, with `OpenPullRequests`; off, the table stays in Antiphon) and its pull request is merged without a person (`AutoMerge`, off by default since GitHub #204, and never for a proposal with an `autoMergeBlock`; `MergeMethod`) once every proposal in it passed or was approved (`merged`); without auto-merge a `LearnProposal` gate waits for a person, whose approval merges it; otherwise it is `gated`: a `LearnProposal` gate on its signals' run with the reasons and the diff of outcomes (`gateId`), which a review policy administrator decides with `POST /api/review-gates/{id}/decision` (`Approve`: approved, then merged with its pull request, which a proposal evaluated in place opens first; `Close`: rejected). Returns the `ReviewLearnProposalDto`. 403 without instance-wide review access; 409 `review_learn_eval_state` for any other status (or a `proposed` one already in a pull request). Reviews write access. |
| GET | `/api/review-learn/changes` | `?repo=` | The rule changes page: the newest learn proposals (at most 500; `total` says how many there are), for a repo (instance-wide access or a grant) or every repo (instance-wide access). Each has what the page needs of the proposal (`status`, `kind`, `repo`, `repos`, `layerKind`, `checkId`, `checkTitle`, `pathGlob`, `filePath`, `summary`, `why`, `patchText`, `problem`, the pull request), `needsPerson` (nothing else moves it on), what the viewer may do (`mayApprove`, `mayOpenPullRequest`, `mayEdit`, `mayDismiss`), the check's findings of the last 90 days where the change applies (`raised`, `dismissed`; live runs only), the `disputes` that led to it (one per person and finding: `repo`, `prNumber`, `findingKey`, `title`, `login`, `name`, `said`, `won` = `person`, `antiphon` or absent while not settled, `threadUrl`, `at`), the A/B in short (`replay`), and once merged `mergedAt`, `mergedBy` (absent when Antiphon merged it without a person) and the check's findings in the 30 days `before` the day of the merge and `since`. `weeks`: the findings of every check in the last 12 weeks. Reviews read access. |
| POST | `/api/review-learn/proposals/{id}/decision` | `{ decision }` | A person decides a suggested rule change. `approve` (one that `needsPerson`, not a guard-refused one) opens its pull request when it has none and merges it, as the approval of its `LearnProposal` gate does; `dismiss` ends it (an open pull request stays open on the code host). An open gate of the proposal is settled with it. Returns `{ change, note }`; `note` says why an approved change is not merged yet. A review policy administrator only, not an agent key (403 `review_learn_forbidden`); 409 `review_rule_change_state`. |
| POST | `/api/review-learn/proposals/{id}/pull-request` | none | Opens the pull request of a suggested rule change now, before its A/B, which still runs. Returns `{ change, note }`. Same access; 409 `review_rule_change_state` when it is in one already or cannot be opened. |
| PUT | `/api/review-learn/proposals/{id}/text` | `{ text }` | A person's own text for a suggested rule change that is not being tested and is in no pull request: the whole file. It is checked against the layers as if merged; one that a guard refuses or that changes nothing is a 400 `review_rule_change_text` and leaves the change as it is. Its A/B result is dropped and a new A/B runs. Returns `{ change, note }`. Same access; 409 `review_rule_change_state`. |
| POST | `/api/review-learn/backfill` | `{ repo?, since? }` | GitHub #204. Classifies the replies on Antiphon's own findings that have no learn signal yet (replies recorded before GitHub #190, or before the instance was upgraded, which a thread sync never classifies again because it skips comments already recorded as finding events), of one repo or every repo, recorded at or after `since`: each is classified as a thread sync would (the fast path, else one batched decision call per run under the run's `Review:Policy:ReplyIntent`, else the regexes; a reply #190 already stamped keeps its reading), its finding event is stamped and a `ReviewLearnSignal` is recorded, so earlier corrections feed the next learn pass. Replies on other reviewers' threads are left out, and finding statuses are not changed. Idempotent: a reply with a signal is never read again. At most 200 replies (oldest first) per call. Returns `{ replies, classified, signals, remaining, problems }`. 403 `review_learn_forbidden` without a review policy administrator (a BYOA key is never one). Reviews write access. |
| GET | `/api/review-runs/{id}/executions/{executionId}/summary` | Optional `?offset=&limit=`. The zero-based Unicode scalar `offset` defaults to 0. `limit` is 4–4,096 UTF-8 bytes of text (default 4,096). | `{ text: string, nextOffset: number \| null }`. Pass `nextOffset` back as `offset` until it is null. Each page reads the current stored summary and keeps Unicode scalars and CRLF pairs whole. 404 for an execution outside the run or an unavailable summary. 422 for an offset beyond the summary or inside a CRLF pair, or for a negative offset or unsupported limit. |
| GET | `/api/review-runs/{id}/executions/{executionId}/output` | | GitHub #167. `ReviewExecutionOutputDto` `{ executionId, kind, iteration, itemKey, output, text, truncated, bytes, maxBytes }`: the execution's stored structured output (collate's candidates and drops, the verifier's kept and dropped lists with line resolution, publish's inline, summary and below-bar lists), redacted as retained transcripts are (secret-named keys masked; secrets and paths in every string redacted). `output` is the JSON when it fits in `maxBytes` (262,144 UTF-8 bytes); otherwise `output` is null, `truncated` is true and `text` holds the first `maxBytes` bytes of the redacted JSON. `Cache-Control: no-store`. 404 for an execution outside the run or the viewer's scope. |
| GET | `/api/review-runs/{id}/executions/{executionId}/artifacts` | | `{ executionId, kind, items: [{ part, attempt, taskId, available, reason }] }`. Parts are `pack`, `input`, `output` and `transcript`. With artifact capture configured, the listing includes retained model calls by attempt. Delegated reviewers can also expose stored packs, task briefs and answers. Missing parts carry a reason. 404 when the execution is outside the run. |
| GET | `/api/review-runs/{id}/executions/{executionId}/artifacts/{part}` | Optional `attempt` for `input`, `output` and `transcript` (defaults to the latest available attempt), plus `offset` and `limit` as for `summary`. | `{ text: string, nextOffset: number \| null }`, paged as for `summary`. 404 for an unavailable part or attempt, or an execution outside the run. |
| GET | `/api/review-runs/{id}/executions/{executionId}/calls` | | `{ executionId, calls: [{ record, requestUrl, responseUrl, transcriptUrl }] }`, oldest first (GitHub #171). `transcriptUrl` (GitHub #199) is the web page `/reviews/{id}/executions/{executionId}/transcript?attempt={attempt}` that shows the call's attempt as a transcript, full width, for a person. One record per model call of the execution (decision, completion and one-shot reviewer calls): `callId` (also the `x-litellm-call-id` sent to the proxy and the trace span's `antiphon.call.id`), `runId`, `iteration`, `executionId`, `attempt`, `callSequence`, `chain`, `entry`, `kind`, `provider`, `transport`, `model`, `resolvedModel`, `usage` (`inputTokens`, `uncachedInputTokens`, `cacheWriteTokens`, `cacheReadTokens`, `outputTokens`, `thinkingTokens`), `costUsd`, `costBasis`, `providerCallId`, `outcome`, `status`, `httpStatus`, `errorClass`, `errorReason`, `errorMessage` (redacted, capped; absent while pull request text is excluded), `requestPart` and `responsePart`. `requestUrl` and `responseUrl` page the call's redacted request (`call-{callId}-request`: the exact HTTP body, or a CLI call's prompt with its `system`/`init` event) and response (`call-{callId}-response`: the raw body, error body or CLI `result` event) through the artifacts route; null when not kept. Retention follows `Review:Artifacts`. 404 when the execution is outside the run. |
| GET | `/api/review-runs/{id}/executions/{executionId}/calls/{callId}` | | `{ record, requestUrl, responseUrl, transcriptUrl }` for one call, as in the list (GitHub #171). 404 when no record is kept for the call or the execution is outside the run. |
| GET | `/api/review-runs/{id}/nodes/{executionId}/artifacts` | | Alias of `/executions/{executionId}/artifacts` (GitHub #110). |
| GET | `/api/review-runs/{id}/nodes/{executionId}/artifacts/{part}` | As for the `/executions/` form | Alias of `/executions/{executionId}/artifacts/{part}` (GitHub #110). |
| GET | `/api/review-runs/{id}/nodes/{executionId}/cache` | | GitHub #136. The execution's model-call cache lookup: `status` (`hit`, `miss`, `bypassed`, null when the cache was not in play), `key`, `kind` (`decision`, `completion`, `reviewer`), `savedUsd`, a one-line `reason` (`miss: cli.version 2.1.327 → 2.1.330; pack.suffix changed; everything else equal`, `miss: no prior entry for this call`), the key `manifest` (`[{ name, hash, label }]`: each named key component with a 12-hex hash and a label; a text component is labelled only by its size, never its content), and `lookups` (every keyed call of the step, `lookupsOmitted` past 32). A miss adds `nearest`: up to 5 earlier executions of the same node and item on the same repository and PR (the newest 20 runs searched), each with `key`, `stored` (its entry still exists), `hasManifest`, `differences` (`[{ name, change, from, to }]`, `change` is `changed`, `added` or `removed`) and `nearest` marking the one the reason names; `differences` at the top level repeats the nearest one's. A hit adds `origin`: `cachedAt`, `hits`, the entry's `manifest`, and the `runId`, `executionId`, `nodeId`, `itemKey` and `iteration` it was made by when that run is in the viewer's read scope (null otherwise). Earlier executions outside the read scope are left out. `Cache-Control: no-store`. 404 when the execution is outside the run or the viewer's scope. |
| POST | `/api/review-runs/{id}/events/replay` | Run GUID. No body or query. | 202 `{ requeued: number }` counts acknowledged Kafka outbox events returned to the pending queue. Already pending events stay queued. A later replay can resend events once they are acknowledged again, using the same event IDs. Requires instance-wide review access. In GitHub sign-in mode, unsigned requests get 401 and repository-scoped sessions get 403 `review_instance_scope_required`. BYOA keys get 403 `byoa_route_not_allowed`. Returns 404 for an unknown run and 409 `review_events_disabled` when `Review:Events:Kafka:Enabled` is false. |
| GET | `/api/review-events/dead-letters` | Optional `after` sequence cursor and `limit` (1–200). | 200 with dead-letter metadata in sequence order. Instance-wide review access required. |
| POST | `/api/review-events/dead-letters/{id}/retry` | Event GUID. No body or query. | 202 requeues the dead letter with its original event ID. Requires instance-wide review access and enabled Kafka events. |
| GET | `/api/review-runs/{id}/artifacts.zip` | `execution` (repeatable execution id), `node` (repeatable step id), `iteration`, `item`, `include` | `application/zip` of the run or the executions picked: `execution` and `node` add executions, `iteration` and `item` narrow them, none of the four is the whole run. `include` is a comma list of `inputs`, `outputs`, `transcripts`, `trace`, `decisions` (blank: all). One folder per execution, `it{iteration}/{step}[/{item}]`: the raw parts by attempt (`{attempt}-{part}.txt`), `output.json` and `summary.md`, `trace.otlp.json`, and with decisions `execution.json` (the execution as the run API shows it) and `step.json` (the step's definition and routes in the pinned workflow). A whole run with the trace adds `run.trace.otlp.json`. `manifest.json` lists each execution's folder, files and the parts not retained with the reason. 422 for an unknown `include` kind or `iteration` below 1, 404 when no execution of the run matches (GitHub #110; picker 2026-12-17). `Cache-Control: no-store`. |
| GET | `/api/review-extensions` | Optional repository key. | The registered HTTP extensions' metadata for that repository, as the Extensions dialog lists it. Instance-wide review access required. See [HTTP extensions](http-extensions.md). |
| POST | `/api/review-extensions/{name}/test` | `{ arguments, context: { repositoryKey } }` (at most 32 KB). | The extension's result from its configured backend; no review records change. 400 without `arguments` or `context.repositoryKey`; 404 for an unknown extension; 403 unless the extension sets `AllowTest`. Instance-wide review access required. |
| GET | `/api/review-runs/{id}/executions/{executionId}/template-render` | | The recorded template override render as JSON: text, SHA-256, section character counts and the inputs the renderer shortened. Needs review artifact storage with PR text retention. 404 when nothing was recorded. Instance-wide review access; `Cache-Control: no-store`. |
| POST | `/api/review-runs/{id}/template-preview` | `{ template, text, iteration?, comment? }` (at most 64 KB); `template` is `categorise`, `select`, `packs`, `verify`, `publish` or (GitHub #278) `summary-layout`, whose `text` is a summary layout (YAML or JSON, bare or under `summaryLayout`) and `comment` is `publish` (the default), `approval` or `gate`. | `{ rendered, sectionCharacters, truncated }` for the proposed text against the run's stored evidence (latest iteration by default), with no review posted and no render recorded. A `summary-layout` renders the run's summary, bot approval or approval gate round summary in that layout whatever the policy's `SummaryShape` and the node's template. 400 for another template or comment, empty text or a template or layout format error (`invalid_review_template`, naming every problem); 404 for an unknown iteration. Instance-wide review access; `Cache-Control: no-store`. |
| GET | `/api/review-runs/{id}/executions/{executionId}/transcripts` | Optional task ID. | Retained CLI streams, native one-shot files and task ranges for the execution; the task ID filters to ranges that task owns. Repository review scope; `Cache-Control: no-store`. |
| GET | `/api/review-runs/{id}/executions/{executionId}/transcripts/{part}` | Optional attempt, zero-based event offset and `taskId`. | A bounded page of JSONL events; `taskId` requires the same ownership check. Repository review scope; `Cache-Control: no-store`. |
| GET | `/api/review-runs/{id}/trace` | Optional `?format=`: `otlp` (default) or `jsonl` (GitHub #112). Optional `?sessions=true` (default `false`, GitHub #127): add the delegated reviewers' session transcripts. | The run as one trace, read through the viewer's scope from what the run already keeps: run, subject, iterations, node executions and gates. No new storage. `otlp` is `application/json`, an OTLP/HTTP JSON `ExportTraceServiceRequest` (resource `service.name` `antiphon-review`, scope `Antiphon.Review.TraceExport`). `jsonl` is `application/x-ndjson`: a header line `{ type: "trace", schema: "antiphon.review-trace.v1", traceId, runId, exportedAt, spanCount }`, then one `{ type: "span", traceId, spanId, parentSpanId, name, kind, startTime, endTime, durationMs, status, attributes, events }` line per span. The trace id is the run id without hyphens, and span ids are stable across exports. Spans are the run (root, with gate events), each iteration, each node execution (a fan-out item under the fan-out that started it) and, for a Prompt execution, one `chat {model}` client span per completion-chain call (start offsets derived from latency). A Decision or Completion execution that stored its chain calls (GitHub #128) gets one `chat {model}` span per stored call too, with `antiphon.call.chain`, `antiphon.call.entry`, `antiphon.call.questions` and `antiphon.call.question_count`; a call placed at its recorded start has `antiphon.timing: recorded`, else `derived`. Calls past the stored cap become one `chat (N more calls)` span holding the rest of the node's usage (`antiphon.calls.omitted`). Older executions keep their usage on the node span. An Agent execution is `invoke_agent {group}` with an `antiphon.agent_task` event per delegated attempt. Attributes use the OTel GenAI names (`gen_ai.operation.name`, `gen_ai.provider.name` and the older `gen_ai.system`, `gen_ai.request.model`, `gen_ai.usage.input_tokens`/`output_tokens`), the OpenInference names (`openinference.span.kind`, `llm.model_name`, `llm.token_count.*`) and `antiphon.*` (cost, cost basis, transport, CLI, cache, outcome, decision fields, redacted summary). `gen_ai.provider.name` and `gen_ai.system` are the GenAI well-known value (`anthropic`, `openai`, `x_ai`, `gcp.gemini`, `aws.bedrock`, `azure.ai.openai`, …) where Antiphon knows the vendor from the provider's configured dialect, CLI profile, agent kind or base URL host, or from its own reviewer names (`claude-cli`, `delegate-codex`, …), else the stored alias; `llm.provider` is OpenInference's name for the same vendor; `antiphon.provider.alias` is always the stored alias (GitHub #131). Tokens and cost are on model-call spans only. An open run or running node ends at export time with `antiphon.in_progress: true`. **Session spans (`sessions=true`, GitHub #127).** For each delegated (`seat`) reviewer execution, the session of each of its reviewer tasks (`AgentTask.ReviewerRunId`/`ReviewerNodeId`, through `AgentTask.AgentSessionId`) is read through the same scope as the run, windowed to the task (rows from its dispatch, else its creation, to its completion), so a pooled session's other tasks never appear. Its `TranscriptEntry` rows become children of the reviewer's `invoke_agent` span: one `chat {model}` client span per `ApiCallId` (usage counted once per call: `gen_ai.usage.input_tokens`/`output_tokens`, `gen_ai.usage.cache_read.input_tokens`, `gen_ai.usage.cache_creation.input_tokens`, `gen_ai.response.model`, `gen_ai.response.id`, `gen_ai.response.finish_reasons`; an API-error stub or error class is `ERROR` with `error.type`; start derived from the row that triggered the call) and one `execute_tool {tool}` span per tool call, paired by `ToolUseId` from call to result (`gen_ai.tool.name`, `gen_ai.tool.call.id`, `gen_ai.tool.call.arguments` redacted and cut to 256 characters, `antiphon.tool.arguments_bytes`, `antiphon.tool.result_chars`; an error result is `ERROR`; a call without a recorded result ends at the next row with `antiphon.tool.result: unrecorded`). Every session span carries `antiphon.agent_task.{id,attempt}` and `antiphon.transcript.{session_id,sequence_from,sequence_to}`. Thinking (`antiphon.thinking`, character count only), turn end (`antiphon.turn_end`), compaction (`antiphon.compaction` with trigger `auto`, `manual` or `unknown`), prompts (`antiphon.user_prompt`), queue operations (`antiphon.queue.*`) and session restarts are span events, on the call's `chat` span when the row belongs to one. No prompt, response, thinking or tool result text is exported. The `invoke_agent` span gets an `antiphon.agent_session` event per task session; with chat spans present, its own usage moves to `antiphon.usage.*` so a backend does not count it twice. At most 200 reviewer tasks, 20,000 rows per session, and 2,000 spans and 2,000 events per reviewer; past those, `antiphon.session.rows_truncated` and `antiphon.session.truncated` (`antiphon.session.spans_omitted`, `antiphon.session.events_omitted`). Codex sessions give one `chat` span per turn (usage on the turn end) and no tool spans, because their transcript does not record tool calls; Grok sessions give `chat` spans per recorded call id (the prompt id, or its response segments' ids) and `execute_tool` spans whose results are mostly unrecorded (Grok records only question-tool results). One-shot (`cli`) reviewers get no session spans. Without the flag the export is unchanged. `Cache-Control: no-store`. 404 when out of scope or missing; 422 for another format; 400 when `sessions` is not a boolean. Mapping and viewer loading: [the trace investigation](../../investigations/2026-12-03-agent-trace-viewer.md). The run page's Trace tab (GitHub #124) draws the `jsonl` form as a waterfall. **GitHub #147:** optional `?content=true` (default `false`) adds the transcripts' text (`input.value`, `output.value`, `antiphon.thinking.text`, `antiphon.prompt.text`), redacted and capped; `sessions=true` also nests each one-shot (`cli`) reviewer's retained attempts and transcripts under its `invoke_agent` span; with either flag the spans get the error roll-up and usage-once passes. 400 when `content` is not a boolean. See [Transcript traces](#transcript-traces-github-147). |
| GET | `/api/review-runs/{id}/about` | | GitHub #374. "What it does" on the run page: `{ headSha, current, lines: [{ text, source: { label, url } }] }`, at most 3 lines from the summary of the run's newest PR deck (one of the current head first). No model call: empty until the run has a deck. A line links to the changed line that holds an identifier it names, or to the pull request when it restates its text; a point with neither is left out. |
| GET | `/api/review-runs/{id}/decks` | | GitHub #217: the run's PR explainer decks and every deck of the same repo and PR the viewer can read, newest first: `{ runId, deckNode, decks: [{ id, runId, repo, prNumber, headSha, iteration, kind, title, focusFile, source (`node` or `on-demand`), createdBy, slides, model, costUsd, createdAt, currentRun, standalonePath, downloadPath }] }`. `deckNode` is the run workflow's `ExplainerDeck` node id, or null (the default graph has none). GitHub #218: each deck also has `promptVersion`, `inputTokens`, `outputTokens`, `regenerationCostUsd`, `totalCostUsd`, `stale` and `staleReason` (another head SHA, an older deck prompt or pending review inputs), and the list has `generation` `{ mode, source, set, policyMode, policySource, userPreference }` (the `deck.generation` in force for this viewer and the layer that set it), `headSha` and `promptVersion` (the cache key the run would use), `state` (`ready`, `stale`, `none` or `disabled`), `currentDeckId` and `estimatedCostUsd` (the mean of the repo's recent decks, or null). GitHub #218 follow-up: each deck also has `previousDeckId`, `previousHeadSha` and `updateMode` (`incremental` when it updated the deck of an earlier head, `rebuild` when written from scratch on request, null for a first deck), and the list has `incremental` (`deck.incremental`, default true) and `budgetChars` (`deck.budgetChars`). GitHub #218 (reopened): the list also has `perSlide` (`deck.perSlide`, default true: a lazy first open writes an outline and each slide when it is opened) and `prefetchNext` (`deck.prefetchNext`, default false: the Deck tab also writes the next pending slide). GitHub #219: the list also includes every deck over several pull requests that has this PR as a member; each deck has `kindLabel` and, for a deck over several PRs, `members` `[{ repo, prNumber, title, runId, headSha, currentHeadSha, moved }]` (the head SHA it pinned, the PR's head now and whether it moved; a member that moved makes the deck stale and `staleReason` names it), and the list has `kinds` `[{ kind, label, scope, outline, description, state, currentDeckId, generation, promptVersion, openPath }]` for `reviewer`, `release`, `summary` (scope `pr`) and `linked`, `release-range` (scope `multi`); `state`, `currentDeckId` and `generation` at the top level stay the reviewer deck's. Until the current iteration has the decisions required by its pinned route, each per-PR kind with history stays stale and has no current ID. Historical decks remain readable. `Cache-Control: no-store`. 403 when the run exists but the viewer cannot read it; 404 when it does not exist. |
| POST | `/api/review-runs/{id}/decks` | Optional `{ focus, rebuild, kind }`: `kind` (GitHub #219) is `reviewer` (the default), `release` or `summary`; `focus` is a changed path or a diff anchor (`diff-<sha256>`, optionally `R12`) from the request URL; `rebuild: true` (GitHub #218 follow-up, the Deck tab's "Rebuild from scratch") ignores any previous deck | GitHub #217: generates a deck now from what the run holds at its latest iteration's pinned head: one model call on the run's deck-node chain, else `completions-cheap`. GitHub #218 follow-up: when the PR has a readable deck at an earlier head and `deck.incremental` is on (the default) and `rebuild` is not set, the deck is an incremental update of it (see the PR explainer deck section); `updateMode` in the row says which. 201 with the deck's listing row. 403/404 as for the list; 409 `review_deck_no_iteration` before intake starts or `review_deck_inputs_pending` while the latest iteration lacks a required categorise or select result. The latter returns Problem Details with `headSha`, `iteration`, `stage`, `missingInputs` and a retry hint in `detail`. Refresh the run and retry when the inputs are ready. The check precedes cache lookup and generation. Neither refusal makes a model call or writes a deck; 503 `review_deck_model_failed` when the chain gives no usable answer. |
| POST | `/api/review-runs/{id}/decks/open` | Optional query `kind` (GitHub #219): `reviewer` (the default), `release` or `summary`; each kind has its own outline, prompt, prompt version, cache key and deck (`/reviews/{id}/decks/current?kind=summary` opens the summary card). GitHub #317: `kind=finding&finding=F3` (the finding's key, any case, or its id) opens the deck for one finding of the run; 400 without `finding`, 404 for a finding the run does not have. No body | GitHub #218: the lazy first open of the deck (the Deck tab, the standalone link `/reviews/{id}/decks/current`, the download). 200 `{ deck, cached, modelCalls }`: the deck stored under repo, PR, run head SHA, kind `reviewer` and the current deck prompt version (this run's, or another readable run's of the same PR) with `cached: true` and `modelCalls: 0`; else one generation call writes every slide (`cached: false`); GitHub #218 follow-up: when a deck of an earlier head exists that call is an incremental update of it (`modelCalls` counts every call of a split update). One generation per cache key at a time. 403/404 as for the list; 409 `review_deck_disabled` when `deck.generation` is `never` for this run or viewer; 409 `review_deck_no_iteration` before intake starts or `review_deck_inputs_pending` while the latest iteration lacks a required categorise or select result. The latter returns Problem Details with `headSha`, `iteration`, `stage`, `missingInputs` and a retry hint in `detail`. Refresh the run and retry when the inputs are ready. The check precedes cache lookup and generation. Neither refusal makes a model call or writes a deck; 503 `review_deck_model_failed`. |
| POST | `/api/review-runs/{id}/decks/multi` | `{ kind, prs, discover, fromRef, toRef, rebuild }`: `kind` is `linked` (this run's PR plus `prs`: `owner/name#12`, a pull request URL or `#12`; `discover` (default true when `prs` is empty) also takes every PR the run's PR body cross-links and every readable review run whose title or branch has the same ticket key, `Review:Policy:Facts:ChangeTicketPattern` or `ABC-123`) or `release-range` (every PR merged between `fromRef` and `toRef` of the run's repo: merge commits and squash merges in the code host's commit list); `rebuild: true` ignores the previous deck | GitHub #219: a deck over several pull requests. Each PR with a readable review run is read from its newest run at its head now and pinned there (`ReviewDeckMembers`); a release PR with no review run is listed with risk `unknown`. 201 `{ deck, cached: false, modelCalls }` after one generation call (an update of the previous deck over the same PRs, `updateMode: incremental`, when one of them moved since); 200 `{ deck, cached: true, modelCalls: 0 }` when this run already has the deck over the same PRs at the same heads and prompt version. The deck lists on every member PR's run page. 400 for another kind, an unreadable PR reference, a named PR Antiphon has no review run of, or a linked change with fewer than two PRs; 403 when a named PR's run is not readable; 409 `review_deck_disabled` (`deck.kinds.<kind>` or `deck.generation` never), `review_deck_range_unreadable`, `review_deck_range_empty`; 503 `review_deck_model_failed`. |
| POST | `/api/review-runs/{id}/decks/{deckId}/slides/{slide}/regenerate` | `slide`: 1-based slide number. No body | GitHub #218: regenerates one model-written slide (the change, a call path, the questions or the rollout) with one call that sends the deck so far as context and asks for that slide's fields only; the result is checked against the diff like a whole deck. The other slides are unchanged; every version of the slide is kept in `slideVersions`. 200 `{ deck, version }` (`version`: `{ slide, version, kicker, title, content, source, model, inputTokens, outputTokens, costUsd, createdBy, createdAt, problems }`). A write returns 409 `review_deck_inputs_pending` with a retry hint if the current or original iteration lacks required decisions. 400 for a slide outside the deck; 409 `review_deck_slide_code_written` for a slide code writes alone (read first, test plan); 409 `review_deck_disabled`; 503 `review_deck_model_failed`. |
| POST | `/api/review-runs/{id}/decks/{deckId}/slides/{slide}/open` | `slide`: 1-based slide number. No body | GitHub #218 (reopened): opens one slide of a deck. A lazy first open writes the deck outline first (`deck.perSlide`, on by default: one small outline call; code's slides written, the model's slides pending and listed 1-based in `pendingSlides` of the open response). Opening a pending slide writes that slide only, with one call that sends the deck so far; it is stored in the deck for every later viewer and its cost and tokens are added to the deck's. A slide already written is served with no call. 200 `{ deck, slide, cached, modelCalls }`. A write returns 409 `review_deck_inputs_pending` with a retry hint if the current or original iteration lacks required decisions. 400 for a slide outside the deck; 409 `review_deck_disabled`; 503 `review_deck_model_failed`. With `deck.prefetchNext: true` the Deck tab also opens the next slide. |
| GET | `/api/review-preferences` | | GitHub #218: the review viewer's own preferences: `{ login, deckGeneration, updatedAt, summaryLayout, peopleDisplay }`; `deckGeneration` is `never`, `lazy` or null (follow the policy); `summaryLayout` (GitHub #278) is the viewer's own summary layout text or null; `peopleDisplay` (GitHub #329) is `avatar`, `letters`, `full`, `auto` or null (follow `People:Avatars:Display`). `Cache-Control: no-store`. |
| PUT | `/api/review-preferences` | `{ deckGeneration }`: `never`, `lazy` or null | GitHub #218: sets the viewer's deck preference. It only lowers the policy's `deck.generation`: `never` hides decks for this viewer; `lazy` allows on-demand generation where the policy allows it. 400 for `auto` (a viewer cannot spend a layer's budget on every run) or any other value. |
| PUT | `/api/review-preferences/summary-layout` | `{ summaryLayout }`: a summary layout (YAML or JSON, at most 8192 characters) or null | GitHub #278: saves the viewer's own summary layout, which the run page's Summary tab previews by default. It changes only that preview, never what is posted (that is `Review:Policy:SummaryLayout`). Null or blank clears it. 400 (`invalid_summary_layout`) for a layout that would not parse, naming every problem. |
| PUT | `/api/review-preferences/people-display` | `{ peopleDisplay }`: `avatar`, `letters`, `full`, `auto` or null | GitHub #329: how the viewer sees people in the queue, the runs list and the run page: `avatar` (avatars only), `letters` (avatar and initials), `full` (full names where there is room) or `auto` (full names in wide places, avatar and initials in table columns, bare avatars where space is tight). A chip steps down while its place is too narrow. Null or blank follows the instance's `People:Avatars:Display`. 400 (`invalid_people_display`) for any other value, in any other spelling. |
| GET | `/api/review-runs/{id}/decks/{deckId}` | | GitHub #217: one deck: `{ deck, story, hunks, problems }`. `story` follows `GET /api/review-decks/schema`. For per-PR decks, optional `story.diffCoverage` lists `{ path, state }` for the whole-deck or outline call. Each state is `full`, `headers`, `summarised` or `noText`. A slide can override this list with its own `diffCoverage`. Policy `deck.diffChars` budgets full sections (default 24000, minimum 500, one third for outlines, individual slides and summary cards). `hunks` lists the changed files (path, status, +/- counts, `diff-<sha256 of path>` anchor, file class) and every hunk with old and new line numbers; `problems` are the engine's notes on references it dropped or claims it downgraded. GitHub #218 follow-up: `update` (null for a first deck) is `{ mode, previousDeckId, previousHeadSha, interdiff (interdiff or full-diff), interdiffNote, interdiffFiles, budgetChars, inputChars, split (single, named-inputs or multi-call), calls: [{ name, model, inputTokens, outputTokens, costUsd, inputChars }], changes: [{ slide, id, kicker, title, status (unchanged, updated, added or removed), note, carriedFrom }] }`; a deck stored in parts is assembled whole. `Cache-Control: no-store`. 403/404 as for the list; 404 for a deck of another run. |
| GET | `/api/review-runs/{id}/decks/{deckId}/download` | | GitHub #217: the deck as one self-contained HTML file (CSS, JS, story and hunks inlined; no CDN), `text/html` attachment named `<repo>-pr<n>-<sha7>-deck.html`. Opens offline; keyboard navigation, `#/N` slide URLs, Before/After (B) and the hunk drawer work in it. 403/404 as for the deck. |
| GET | `/api/review-runs/{id}/decks/{deckId}/images/{image}` | `image`: the image block's id (`img1`, ...) | GitHub #315: one screenshot of the deck, read through the code host with the run's credentials from the PR's own repository (the block's address is only mapped to a commit and path). PNG, JPEG, GIF or WebP of at most 5 MB; `private, max-age=3600`, `nosniff`. 404 when the deck has no such image or it cannot be read; the run's read scope as the deck (403) |
| GET | `/api/review-decks/schema` | | GitHub #217: the published JSON Schema (2020-12) of the deck's story JSON; `$defs/answer` is the part the model writes, the deck node's output schema. `application/schema+json`. |
| GET | `/api/review-runs/{id}/executions/{executionId}/trace` | Optional `?format=`: `otlp` (default) or `jsonl`. Optional `?attempt=N` (one retained attempt, 1 or more), `?part=` (`transcript`, `transcript-native` or `transcript-range-{id}`: map only that transcript) and `?content=true` (default `false`). | GitHub #147. One execution's retained attempts and transcripts (Claude Code session JSONL, `claude -p` stream-json, Codex rollouts and `codex exec --json`, Grok session updates) as one trace, in the run's trace (trace id = run id; the root is the execution's own run-trace span, same span id). Read through the viewer's scope first, then the attempts under the artifact routes' rules (no transcripts while `Review:Artifacts:ExcludePullRequestText`; a delegated reviewer's brief and answer from its task when the store keeps none). Content off by default; with `content=true`, redacted and capped. `Cache-Control: no-store`. 404 (masked with sign-in) when the run or execution is out of scope or missing, or the execution belongs to another run; 422 for another `format`, `attempt` below 1 or a `part` that is not a transcript part; 400 when `content` is not a boolean. Span model: [Transcript traces](#transcript-traces-github-147). |
| GET | `/api/review-runs/{id}/findings` | `?status=` | `{ items: ReviewFindingDto[], total }`. GitHub #167: each finding's `placement`, `placementReason` and `roundBar` (see `ReviewFindingDto`). GitHub #335: `reactions` (null until one was seen): `positive`, `negative` and `items` (`login`, `content` as GitHub names it, `meaning` `positive`/`negative`/`ignored`, `reactedAt`), the reactions still on the finding's inline comment at the last sync. |
| GET | `/api/review-runs/{id}/context-reads` | none | `{ runId, summary, iterations: [{ iteration, groups, repeats }] }` (GitHub #274) |
| GET | `/api/review-runs/{id}/findings/dropped` | none | `{ items: DroppedFindingDto[] }` |
| GET | `/api/review-runs/{id}/findings/export` | none | `{ runId, exportedAt, posted, notPosted, dropped }` |
| GET | `/api/review-runs/{id}/packs/{iteration}/{group}` | Run GUID, integer iteration and URL-encoded reviewer group key. No body or query. | 200 with the stored pack as `text/markdown; charset=utf-8`. In GitHub mode, accepts a repository-granted cookie or the active reviewer task token for the exact tuple. Denied and missing packs use the same 404 Problem Details. |
| POST | `/api/review-runs/{id}/refresh` | | 202. **Sync from code host** reads the PR and syncs threads. Under the effective automatic update policy a moved head can start a `push` iteration and an unchanged failed run can retry with `recheck`. A pause or disabled updates prevents both. Completed checks follow the same policy and can still advance CI on the reviewed head. Demo runs are only re-announced. |
| POST | `/api/review-runs/{id}/fix-check` | Optional `{ steerPrompt? }` (up to 4,000 characters) | GitHub #320. Run only fix verification at the live PR head, even without a push. Returns 200 with a `FixVerifyReport` containing `head`, `since`, `method`, `note` and per-finding `verdicts`. Includes open findings, unconfirmed personal Fixed actions and Accepted or Deferred findings where the PR author names a fixing commit. Records a `fix-check` execution at iteration zero, queues thread replies and resolutions, and posts a short summary when allowed. No round, reviewer call or automatic cap charge. Out-of-scope runs return 404. A busy, terminal, dry, pinned or non-PR run, closed PR, disabled or unavailable verifier, or a concurrent change returns 409. |
| POST | `/api/review-runs/{id}/reconcile` | Optional query `comment=true` | GitHub #66. Syncs the PR's threads, checks open findings against the current head, replies "still present" once per head, lets finding sync resolve the fixed threads, records a `review-run-reconcile` node, and optionally posts the summary on the PR. Works on Merged and Closed runs. 409 for a dry run or a run without a PR. Other reviewers' open threads get a model verdict (`Review:Policy:ThreadVerdictChain`): addressed threads get a reply, and are resolved with `ResolveOthersThreads`; not-addressed ones get a "still open" reply with `ReplyToOthersThreads`. CARD-2154: replies cite the thread's `file:line` and go only to the authors `OthersReplyAudience` allows (default `bots`: a person's thread gets no reply until it is `all`); a mid-band answer replies "could not decide". An open thread is resolved only when its line is in the file at the head, by `ResolveOthersThreads` or, with `ResolveOthersOnAuthorApproval` (default off), when its author approved the PR after the thread. A thread already outdated gets one "Outdated at" reply on a verdict pass (reconcile, or merge/close and later pushes with `AutoThreadVerdicts`, default off), to the authors the audience allows, with no model call. CARD-2452: it is resolved without a `file:line` citation when `ResolveOthersThreads` is on, or when `ResolveOthersOnAuthorApproval` is on and its author approved the PR strictly after the thread; a resolve whose author the audience excludes posts no reply and still resolves the thread. Once per thread; the thread sync itself stays quiet. GitHub #115: after a moved head the fix check (`Review:Policy:FixVerify`) judges Antiphon's open findings first, with the anchor rule as backup; the report's optional `fixCheck` holds its verdicts. |
| POST | `/api/review-runs/{id}/publish-dry-run` | Optional query `approve=true` | GitHub #88. GitHub #209: with `approve=true`, when the bot already approved that head on the code host no second approval is posted; the `published-approval` write records `already approved at <sha> by run <id>` instead (bot-approve does the same on a live run). Posts a dry run's last recorded review (and with `approve=true` its recorded approval) to the code host as recorded, without re-running a model, maps the posted comments to their findings, and records a `published` dry-run write. CARD-2217: each post runs under the run's write lock and is saved before the next starts (the review and its thread links first, then the approval as its own `published-approval` write), so two calls never both post, a failed approval keeps the posted review, and a retry with `approve=true` only approves. 409 `review_not_a_dry_run`, `review_dry_run_in_progress` (the run is Queued or Running), `review_dry_run_nothing_recorded`, `review_dry_run_published` (everything asked for is already posted for that head) or `review_dry_run_stale` (the PR head moved); 503 `review_code_host_*` when the code host refuses the review or the approval. GitHub #144: a BYOA key needs `reviews.write`, and with `approve=true` also `reviews.approve` (else 403 `byoa_scope_required`). Returns the run detail. |
| POST | `/api/review-runs/{id}/rounds` | `ReviewRoundRequest` (body optional) | `ReviewRunDetailDto`. Stores the steer on the run for the packs. A run waiting at `await-fixes` completes that wait with `recheck` and stays in the same round. An approved, awaiting-merge or failed run rereads the PR and starts a `recheck` iteration. If the head has moved, the round number increases. This supersedes the parked wait and returns any outstanding `antiphon/approval` to pending. 409 `review_run_at_gate` at a gate for a comment command (a person's request decides the gate, below), `review_run_finished` (merged or closed), `review_run_busy` (queued or running; GitHub #328: also when a push or another request took the run between this request's read and its save), `review_run_not_walked` (demo data), 422 for a steer over 4,000 characters, or 503 when the code host fails. GitHub #310: at an open human gate (`human-review`, including the bot-round-limit hold after a push, or `human-approve`) a signed-in person's request is that gate's `AnotherRound`, decided as them with the steer (the gate's rights apply: 403 `review_gate_not_decider` or `review_gate_repo_permission` with the reason when they may not decide it); comment commands and reconciliation still get 409 `review_run_at_gate`, whose message names Another round. GitHub #308: a round that starts clears the run's `pendingRound` (the debounced round a push was waiting for), so none fires later at its old time; every run summary, run detail and queue item carries `pendingRound: { latestHead, reviewedHead, dueAt, maxDueAt, debounceSeconds, updatesSinceReview, lastPushAt, lastPushBy, paused }` while one is pending, and `pending:true` filters the runs list and queue to them. |
| PUT | `/api/review-runs/{id}/ignore` | | GitHub #344. The viewer ignores the run's pull request in their own review queue: one row per pull request and person, so every run and round of it stays ignored; ignoring again restarts the ignore. Their sections leave it out by default ([queue-sections.md](queue-sections.md#ignoring-a-pull-request-github-344)), their personal chaser digest leaves it out, and everyone else still sees it. Returns the run summary. Every run summary (list, queue item, run detail) carries `ignoredByMe`, `ignoreCount` and `ignoredBy: [{ login, displayName, at }]` (the people who ignore the PR now, oldest first), and `ignoreBack` when the viewer's own ignore no longer holds under `Review:Queue:IgnoreUntil` (`you were assigned`, `you were named`, `a new gate opened`, `new commits were pushed`). The `q` qualifiers `ignored:me`, `ignored:<login>` and `ignores:>N` filter by them. 404 out of scope; 400 without a signed-in viewer. |
| DELETE | `/api/review-runs/{id}/ignore` | | GitHub #344. The viewer stops ignoring the run's pull request (nothing to remove is not an error). Returns the run summary. |
| POST | `/api/review-runs/{id}/pause` | Optional body `{ reason?, until? }` (a reason of at most 500 characters; `until` an auto-resume time, in the future and at most 30 days ahead) | CARD-2540 (GitHub #297). Pauses automatic review rounds on the run's PR, as `/antiphon pause` does: it records the PR's `updates` override with the viewer as actor and the reason, a `Pause` trigger decision (on the review stream as `review.trigger.decided`) and the run's policy reason, and posts a PR comment that names who paused, why, and how to resume (the reason is posted inert: on one line, in a code span, with no mention or HTML comment; `paused.reason` keeps it as typed). While paused, a push or base move starts no round: the run falls behind, and the "behind" notice names the pause. A manual round (`POST /rounds`, the run page's **Review latest changes**) reviews the current head and leaves the pause in place. While paused, a new head's `antiphon/approval` status is pending with "Automatic review paused by …" rather than the plain "behind" text, and the run's `behindCommits` counts the commits the head adds to the reviewed one (the code host's compare; null when not read). With `until`, the PR comment says until when, and the auto-resume pass (every minute) resumes the pause once the time has come, as `resume` does, with `antiphon (auto-resume)` as the actor and its own PR comment. Pausing again replaces the reason and the time. Returns the run detail, whose `paused` is `{ by, at, reason, until }` (also on every run summary; null when not paused or on a dry run). The runs list and queue filter paused runs with `paused:true`. 404 out of scope; 409 `review_run_dry_run`, `review_run_finished` or `review_run_not_pr`; 400 for a longer reason, or an `until` in the past or more than 30 days ahead. BYOA: `reviews.write`. |
| POST | `/api/review-runs/{id}/resume` | Optional body `{ reason? }` | Resumes automatic rounds on the run's PR, removes the pause and clears the run's policy reason and `paused`. The `Resume` decision records the trimmed reason or the default message for a blank or omitted reason. The PR comment names the viewer and renders any reason as inert text, as for `pause`. A reason longer than 500 characters after trimming returns 400 and leaves the pause in place. The next push starts a round according to the trigger policy. Returns the run detail. Same refusals as `pause`. BYOA: `reviews.write`. |
| POST | `/api/review-runs/publish-dry-runs` | Optional query `repo` (`owner/name`, any case), `maxAgeDays` (dry runs started within that many days), `outcome` (`any`, the default; `clean`: no open findings; `findings`), `approve=true`, `preview=true` | GitHub #145. Bulk `publish-dry-run`: publishes every settled (`Closed`) dry run of a PR that still has its recorded review left to post (with `approve=true`, also its recorded approval; a clean run's approval alone is enough), newest dry run per PR only. Eval runs are never taken. A run is posted only when its PR is open, still at the recorded head, and has no open live run. At most 100 are posted per call (the rest are `skipped-limit`; call again). `preview=true` posts nothing. Returns `ReviewDryRunBulkPublishDto` `{ preview, approve, items, wouldPublish, published, skippedStale, skippedClosed, skippedOther, failed, truncated }`, newest first; each item is `{ runId, repo, prNumber, title, headSha, startedAt, outcome, openFindings, writes, result, detail }`, where `writes` lists what is left to post and `result` is `would-publish`, `published`, `skipped-stale` (PR moved since this dry run), `skipped-closed`, `skipped-live` (a live run is open on the PR), `skipped-superseded` (a newer dry run of the PR), `skipped-limit` or `failed` (the reason in `detail`). 422 for another `outcome` or a `maxAgeDays` below 1. BYOA: `reviews.read` for a preview, `reviews.write` to post, and `reviews.approve` as well with `approve=true`. |
| POST | `/api/review-runs/{id}/promote-dry-run` | Optional query `approve=true` | GitHub #145. Turns a settled dry run into a live run on the same head. It posts what the dry run recorded and has not published (its last recorded review with the comment-to-finding mapping, as `publish-dry-run` does; with `approve=true` its recorded approval; and the last recorded commit status of each context at that head). Then the run stops being a dry run (`dryRun: false`) and becomes the PR's open run. The step the dry run stopped at (outcome `would-wait` at a gate or wait, or `dry-run-complete` before branch maintenance) is queued again, so the executor runs it live and the workflow continues from there: a gate opens, a wait parks the run for fixes or a merge, branch maintenance updates and merges. Steps before it are not run again and no model is called for them. The dry run's writes stay in `dryRunWrites`, with `published` and a `promoted` write added. 409 `review_not_a_dry_run`, `review_dry_run_in_progress`, `review_dry_run_not_promotable` (it ended elsewhere, for example `Failed`, at a loop limit, or with the PR merged or closed at intake), `review_dry_run_approval_required` (it recorded an approval, which a live run would have posted: send `approve=true`), `review_open_run_exists` (another run is the PR's open run; `openRunId` names it; close it first), `review_dry_run_pr_closed` or `review_dry_run_stale` (the PR head moved: start a live run instead); 503 `review_code_host_*` when the code host refuses a post. Returns the run detail. BYOA: `reviews.write`, and `reviews.approve` as well with `approve=true`. |
| POST | `/api/review-runs/{id}/visit` | | `{ lastOpenedAt }`: when the viewer last had the review open before this visit, or null the first time. The page calls it on opening and every 5 minutes while it is visible. Kept per pull request and person, and told to that person only; seen again within 30 minutes it is the same visit. 400 without a signed-in viewer, 404 out of scope. A BYOA key cannot call it, so an agent reading a review is not a visit. |
| POST | `/api/review-runs/{id}/stop-round` | Optional body `{ reason? }` (at most 2,000 characters) | GitHub #373. `ReviewRunDetailDto`. Stops the round being reviewed and keeps the review open: its reviewers are stopped (what they spent is kept), nothing is posted, `antiphon/review` stays pending, and the run waits (`AwaitingFixes`, `stoppedRound` says who and why) for a push or a requested round, which reviews the same changes. Records a `review-round-stop` node (iteration 0). 409 `review_round_not_running` when no round runs, its findings are being posted, or for a dry run. |
| POST | `/api/review-runs/{id}/close` | `CloseReviewRunRequest` `{ reason? }` (body optional; at most 2,000 characters, default `closed by <login>`) | `ReviewRunDetailDto` with status `Closed`, stage `Done`. Under the run's write lock it marks open gates `Done` with `closed: <reason>`, skips Pending, Running and Waiting nodes (reviewer items as `superseded`, so their reviewer tasks are retired) and records a `review-run-close` node (iteration 0) with the actor, reason and previous status. History stays. A walk in flight discards its next save, so it never reopens the run. Pending polling acknowledgements are still sent. Closing a `Closed` run changes nothing. 404 when the run is outside the viewer's scope, 409 `review_run_finished` for a `Merged` run, 422 for a reason over 2,000 characters. |
| GET | `/api/review-runs/{id}/change` | none | GitHub #236. `RunChangeDto { runId, repo, prNumber, headRef, builtBy, fixes, openFindings, canFix, cannotFixReason }`: the agent task or card that built the PR (`builtBy`, null for a personal PR), every "send agent to fix" on the run with its agent's state, and whether a fix can start now. GitHub #237 adds `strip` (the change's flow stage strip, the same object as on the change page; null until the PR is classified). Same scope as the run. See `docs/antiphon-api.md` and `docs/features/017-team-home/design.md` ("Phase 2 as built", "Phase 3 as built"). |
| POST | `/api/review-runs/{id}/fix` | `SendToFixRequest { findingIds?, includeChecks?, note? }` (body optional) | GitHub #236. 201 `SendToFixResultDto { fix, alreadyRunning, message }`: resumes the agent that built the change with the open findings (Open, WillFix, Accepted; a Disputed one only when `findingIds` names it) and, when asked or when none is open, the head's failed checks; else starts a Code task in a worktree of the project that has the repo. 200 with `alreadyRunning` while an earlier fix's agent still works. 409 `change_fix_not_pr`, `change_fix_finished`, `change_fix_nothing`, `change_fix_no_checkout`. Instance-wide access; BYOA `reviews.write` and `agents.write`. |
| POST | `/api/review-findings/{id}/responses` | `FindingResponseRequest` | `ReviewFindingDto` |
| POST | `/api/review-findings/{id}/events/{eventId}/intent` | `ReplyIntentCorrectionRequest` `{ outcome, standingInstruction?, instruction?, scope?, scopePath? }` | GitHub #190. `ReviewFindingDto`. A person corrects a reply's classification; the correction is a learn signal of its own (`reply-intent-correction`, classifier `user`, `correctsSignalId`) on the store and the event stream (`review.learn.signal_recorded`). Neither the event nor the finding's status changes. 409 `review_reply_not_classified` for an event that is not a classified reply. |
| POST | `/api/review-findings/{id}/fix-verdict` | `{ decision }`: `fixed` (Confirm fixed) or `present` (Still present) | GitHub #320. `ReviewFindingDto`. A person's answer to the finding's latest fix-check verdict when it is unconfirmed (`unverified` with a probability below `Review:Policy:FixVerify:Threshold`). `fixed` sets `Fixed` with the person's `Fixed` event ("Confirmed fixed. The fix check at `<sha>` said ..."): it is not a claim, so no later fix check reopens it, and finding sync resolves the thread. `present` records the person's reply ("Still present. ..."), posted on the thread, and reopens a `WillFix` finding or a person's unconfirmed `Fixed`; `Accepted` and `Deferred` keep their status. Every finding in `GET /api/review-runs/{id}/findings` carries `fixCheck` (`verdict`, `leaning`, `confidence`, `threshold`, `commit`, `citation`, `head`, `detail`, `excerpt`, `checkedAt`, `decision`, `decidedBy`, `decidedAt`, `canDecide`) when a fix check judged it. 409 `review_fix_verdict_not_unconfirmed` when the latest verdict is not unconfirmed or was already answered, `review_run_finished` on a finished run; 422 for another decision. |
| POST | `/api/review-findings/{id}/sync/retry` | none | GitHub #363. Retry now: the finding's (or the run's) Failed responses are Pending again with their attempt count reset, and one finding sync pass runs at once. `ReviewSyncRetryDto { reset, handled }`. A reply that posted before is not posted again (the failed operation and the reply receipt say so): only the resolve is retried. Refresh does not retry failed syncs. Why a sync failed is on every finding and response in `GET /api/review-runs/{id}/findings` as `syncIssue` (`operation`: `reply` (nothing posted) or `resolve` (the reply posted, the thread was not resolved), `kind`: the code host's failure kind or `NoAccess` (a resolve skipped because the reviewer account has read access, #356), `message`, `attempts`, `attemptedAt`, `nextAttemptAt`). An unavailable or rate-limited host is retried on the next pass once, then with backoff (1, 2, 4 ... minutes, at most an hour); another permanent failure is tried 3 times in all; a refusal (403) waits for a manual retry. A thread resolved on the code host (by anyone) settles a resolve-only failure. 404 for a finding or run the viewer cannot see. BYOA `reviews.write`. |
| POST | `/api/review-runs/{id}/sync/retry` | none | GitHub #363. Retry now: the finding's (or the run's) Failed responses are Pending again with their attempt count reset, and one finding sync pass runs at once. `ReviewSyncRetryDto { reset, handled }`. A reply that posted before is not posted again (the failed operation and the reply receipt say so): only the resolve is retried. Refresh does not retry failed syncs. Why a sync failed is on every finding and response in `GET /api/review-runs/{id}/findings` as `syncIssue` (`operation`: `reply` (nothing posted) or `resolve` (the reply posted, the thread was not resolved), `kind`: the code host's failure kind or `NoAccess` (a resolve skipped because the reviewer account has read access, #356), `message`, `attempts`, `attemptedAt`, `nextAttemptAt`). An unavailable or rate-limited host is retried on the next pass once, then with backoff (1, 2, 4 ... minutes, at most an hour); another permanent failure is tried 3 times in all; a refusal (403) waits for a manual retry. A thread resolved on the code host (by anyone) settles a resolve-only failure. 404 for a finding or run the viewer cannot see. BYOA `reviews.write`. |
| POST | `/api/review-runs/{id}/responses` | `{ responses: (FindingResponseRequest & { findingId })[] }` (one submitted review) | `{ items: ReviewFindingDto[] }` |
| GET | `/api/review-queue` | `?scope=Mine\|Teams\|MyPrs\|All&login=&q=` | `{ items: QueueItemDto[], total }`. GitHub #288: `MyPrs` is the open gates on the viewer's own PRs; `Mine` and `Teams` leave those out (`All` keeps them). GitHub #280: `q` filters the items by their run with the review list query, as on `GET /api/review-runs`. GitHub #281: each item's run carries `sections`, the keys of the viewer's sections whose query matches it. |
| GET | `/api/review-queue-filters` | | GitHub #280. `{ filters, saved, on, qualifiers }`: the named filter chips the viewer is offered (`Review:Policy:QueueFilters`, then the org and team layers of their teams; each `{ name, query, defaultOn, icon, source }`), their own saved filters (`source: "mine"`), the chips they toggled (`name: bool`) and the query syntax's qualifiers (`qualifier`, `values`, `example`, `meaning`). See [queue-filters.md](queue-filters.md). |
| PUT | `/api/review-queue-filters` | `{ saved?: [{ name, query, default? }], on?: { name: bool } }` | GitHub #280. Keeps the viewer's own filters (at most 50; unique names without commas, queries that read, `default` `on` or `off`) and toggles; a part left out keeps what is stored. A filter that would not work is a 400 `invalid_query` naming it. Returns the `GET` shape. |
| GET | `/api/review-queue-sections` | | GitHub #281. `{ sections, state }`: the viewer's sections in order (built-in, `Review:Policy:QueueSections`, the org and team layers of their teams, then their own; each `{ key, name, query, builtIn, order, collapsed, hidden, repeat, source }`) and their fold and hide choices (`key: { collapsed, hidden, ignored }`; GitHub #344: `ignored` is what the section does with the viewer's ignored PRs, `show` or `only`, absent `hide`). See [queue-sections.md](queue-sections.md). |
| PUT | `/api/review-queue-sections` | `{ personal?: [{ name, query, order?, repeat? }], state?: { key: { collapsed?, hidden?, ignored? } } }` | GitHub #281. Keeps the viewer's own sections (at most 30; unique names without commas, queries that read) and choices; a part left out keeps what is stored. A section that would not work is a 400 `invalid_query` naming it. Returns the `GET` shape. |
| GET | `/api/review-chasers/preview` | Query `team` (`org/team`) or `login` (default the viewer) | GitHub #284. The review chaser's digest as it would go out now, not sent: `{ kind, target, on, text, items: [{ runId, repo, prNumber, title, author, since, waitingHours, action, link }], total, query, link, sendsTo, wouldSend, reason, nextAt, lastSentAt, timeZone, because, sections: [{ title, query, link, items, total, problem, maxLines }], maxLines, quietWhenEmpty }` (GitHub #333: a team digest's sections; the one default section when none is set. GitHub #345: the resolved line limits, each section's and the chaser's, and `quietWhenEmpty`, as the `review.digest.ready` event also carries them). `reason` says why it would not be sent (off, opted out, nothing to list, the same list sent within `RepeatAfterHours`) or that it has nowhere to go but the `review.digest.ready` event. A team the viewer is not in, or another person's digest, is a 403 without instance-wide access. See [chasers.md](chasers.md). |
| GET | `/api/review-stats-digests/preview` | Query `team` (`org/team`) or `login` (default the viewer), `period` (`daily` or `weekly`, default weekly) | GitHub #298. The stats digest that would go out at its next time, not sent: `{ kind, period, target, on, text, stats, sendsTo, wouldSend, reason, nextAt, lastSentAt, timeZone }`. A team the viewer is not in, or another person's digest, is a 403 without instance-wide access. See [stats-digests.md](stats-digests.md). |
| POST | `/api/review-gates/{id}/assign` | `{ login? }` (omit = random from the user owners and each owner team's members: an `@org/team` listed by the code host when it can, else that team's `Review:Viewers`; excluding the author and anyone who passed; 409 `review_no_eligible_reviewer` when nobody remains) | `ReviewGateDto` |
| POST | `/api/review-gates/{id}/pass` | `{ reason }` ("not me") | `ReviewGateDto` |
| POST | `/api/review-gates/{id}/nudge` | (none) | GitHub #288: the PR's author pings whoever the open gate waits on: the assignee's linked chat accounts, else the gate team's chaser channel (`Review:Policy:Chasers` Team `Channel`). `{ gateId, to, sentTo[], at, nextAt, text }`; a `review.nudge.sent` event records it (with review events on). 409 `review_nudge_not_author` for anyone else, `review_nudge_too_soon` within 30 minutes of the last nudge on the gate, `review_nudge_no_one` with no assignee and no team. |
| POST | `/api/review-gates/{id}/decision` | `GateDecisionRequest` | `ReviewRunDetailDto` |
| POST | `/api/review-gates/{id}/undo` | none | GitHub #370. Takes an approval back until the pull request is merged: the gate opens again in the same round, `antiphon/approval` goes to pending, the bot's approving review is dismissed and the PR is told. The old gate keeps `undoneAt` and `undoneBy`. Same rights as the decision. 409 `review_gate_cannot_undo` (not an approval of the current round, given on the code host, merged, or a newer push) or `review_run_busy`. |
| GET | `/api/asks` | `?state=open` (default) `\| history \| all \| answered \| expired \| cancelled`, `?limit=` (50, at most 200) | GitHub #183. The signed-in person's asks (they are a recipient), newest change first, without threads: `AskDto[]` (`id`, `version`, `kind` `review-gate`/`card-question`/`agent-question`, `subject { kind, id, link }`, `title`, `body` markdown, `actions[] { id, label, command, style, needsReason, confirm, answers, uiOnly, description }`, `allowsPrompt`, `recipients[] { login, reason }`, `state`, `answeredBy`, `answeredAt`, `answerActionId`, `answerText`, `expiresAt`, `escalation`, `deferredUntil`, `closedReason`, `canAct`). A review gate opens an ask (the sweep, every `Asks:SweepSeconds`) for its assignee, else its code owners and owner-team members (`Review:Viewers`), else the person who started the run; never the PR author. BYOA `cards.read`. |
| GET | `/api/asks/{id}` | | GitHub #183. One `AskDto` with its `thread[] { seq, at, author, channel, kind (action, refusal, prompt, reply, note, reminder), text, actionId, pending }`; 404 unless the viewer is a recipient or opened it. |
| POST | `/api/asks/{id}/act` | `AskActRequest { text?, actionId?, reason?, version?, channel? }`: a command as typed (`/accept`, `/reject <reason>`, `/explain`, `/defer 2h`, `/help`, an option such as `/a` or `/answer q2 B`) or free text (a prompt), or a button's `actionId` with its `reason` | GitHub #183. `AskActResultDto { applied, reply, ask }`. An answer is applied through the subject's own service with the API's checks, as the viewer: a review gate's `/accept` is `Approve` and `/reject` is `Close` with the reason (`POST /api/review-gates/{id}/decision`; a BYOA key also needs `reviews.approve`); a card question's option is the person's grill answer; a review finding's `/fixed`, `/wontfix <reason>` and `/dispute <reason>` are the PR author's finding response (`POST /api/review-findings/{id}/responses`: Fixed; `/wontfix` is Dismiss, by design, with the reason, and only the PR author may use it (403 `ask_wontfix_not_author` for anyone else); `/dispute` is Dispute with the reason, which a reviewer settles; a BYOA key also needs `reviews.write`), with a learn signal (classifier `ask`). `/explain` and free text go to the subject's agent (a gate: the `Asks:ExplainChain` completion chain; a card: the card's agent session; an agent's question: the asking session) and the reply lands in the thread. 403 `ask_not_recipient` (says who can act) for someone not asked, or the subject's refusal (`review_gate_not_decider`, ...); 409 `ask_already_answered` "Already answered by X at T."; 400 `ask_command_unknown` (lists the actions); 409 `ask_version_stale` when the action is no longer offered. Refusals are recorded in the thread; nothing else changes. BYOA `cards.write`. |
| POST | `/api/asks/{id}/reply` | `{ text }` | GitHub #183. An agent's answer to a prompt, into the thread (author kept); 409 `ask_no_prompt` when nothing was asked. Returns the `AskDto`. BYOA `cards.write`. |
| POST | `/api/asks` | `CreateAskRequest { title, recipients[], body?, options?[] { id, label }, allowsPrompt?, replySessionId?, expiresInMinutes?, link? }` | GitHub #183. An agent asks people a question (kind `agent-question`): each option is an action `/<id>` (none: `/answer <text>`); the answer and any prompt go to `replySessionId` through the session queue. 201 `AskDto`. BYOA `cards.write`. |
| GET | `/api/asks/links` | Optional `?all=true` (also revoked links) | GitHub #183 phase 2. The viewer's linked chat accounts: `ChatLinkDto[] { id, provider, workspace, providerUserId, displayName, conversationId, enabled, createdAt, revokedAt, revokedBy }`. `enabled` is whether asks are delivered to that account. BYOA `cards.read`. |
| POST | `/api/asks/links/code` | | GitHub #183 phase 2. A one-time link code for the viewer: `ChatLinkCodeDto { code, expiresAt, instructions }`. The person sends `/link <code>` to the bot from the Slack or Telegram account, through a trusted gateway (`Asks:Chat:Gateways`), and the account is linked to their login; asks of the chat kinds (`Asks:Chat:Kinds`) then reach it with their actions, and actions from it act as the login. The code is 8 characters, kept only as a SHA-256, single use, and lives `Asks:Chat:LinkCodeMinutes` (10). Not open to BYOA keys. |
| POST | `/api/asks/links` | `{ provider, workspace?, providerUserId, conversationId, gatewayId, login, displayName? }` | GitHub #225. An instance administrator (instance-wide review access, on `Review:WorkflowEditors` when that list is set, not a BYOA key) links a chat account to `login` without `/link`, for a host where nobody can message the bot (the chat app may not read direct messages). `conversationId` is where the asks go; `gatewayId` must be in `Asks:Chat:Gateways`. Any active link of the same account is revoked (by the administrator). Recorded like a `/link` link: an inbound receipt with outcome `admin-link` and a log line naming the administrator; the login's open asks are routed to it at once. 201 `ChatLinkDto`; 403 `ask_link_admin_required`; 409 `ask_chat_disabled`; 422 for a missing field or an untrusted gateway. |
| PUT | `/api/asks/links/{id}` | `{ enabled }` | GitHub #183 phase 2. Pauses or resumes delivery of asks to that linked account (the viewer's own links only; 404 otherwise). Returns the `ChatLinkDto`. BYOA `cards.write`. |
| DELETE | `/api/asks/links/{id}` | | GitHub #183 phase 2. Revokes the viewer's linked account (kept as the record, with `revokedAt` and `revokedBy`); 204, or 404 for a link that is not the viewer's or already revoked. BYOA `cards.write`. |
| GET | `/api/asks/preferences` | | GitHub #183 phase 3. The viewer's ask preferences: `AskPreferencesDto { findingAsks, findingMinSeverity, findingMaxPerRound, quietHours, timeZone, digestMinutes, lastDigestAt, immediateKinds }`. `findingAsks` (default true): posted findings on the viewer's pull requests at or above `findingMinSeverity` reach them as `review-finding` asks (`/fixed`, `/wontfix <reason>`, `/dispute <reason>`, `/explain`), at most `findingMaxPerRound` per pull request and round; only with a linked chat account. The grill's Q5: `findingMinSeverity` and `findingMaxPerRound` are the values in effect (the person's own `ownFindingMinSeverity`/`ownFindingMaxPerRound`, else `Asks:Findings:MinSeverity` (Minor) and `MaxPerPullRequestRound` (3), given as `defaultFindingMinSeverity`/`defaultFindingMaxPerRound`); `findingDelivery` is `each` (one message per finding) or `digest` (listed in a digest only). BYOA `cards.read`. |
| PUT | `/api/asks/preferences` | `UpdateAskPreferencesRequest { findingAsks?, quietHours?, timeZone?, digestMinutes?, findingDelivery?, findingMaxPerRound?, findingMinSeverity?, chasers? }` | GitHub #183 phases 3 and 4 and the grill's Q5. Changes the viewer's own preferences; a null field keeps its value. GitHub #284: `chasers: false` opts out of the personal review chaser (the scheduled list of their PRs that wait on them); the `AskPreferencesDto` carries `chasers` too. `findingAsks: false` opts out of findings sent to PR authors. `findingDelivery` is `each` or `digest`; `findingMaxPerRound` is 1 to 50 (0 back to the default); `findingMinSeverity` is `Nit`, `Minor`, `Major` or `Blocker` (empty back to the default). `quietHours` is `HH:mm-HH:mm` in `timeZone` (an IANA name; UTC by default), and an empty string clears it. `digestMinutes` runs from 0 (at once) to 10080. During quiet hours, or within `digestMinutes` of the last digest, low-urgency asks (kinds not in `Asks:Digest:ImmediateKinds`, which are `review-gate` and `agent-question`) wait. They then go to chat with one digest message. A bad value is a 422 (validation). Returns the `AskPreferencesDto`. BYOA `cards.write`. |
| POST | `/api/asks/smoke-test` | `AskSmokeTestRequest { waitSeconds? }` (default 20, at most 120) | GitHub #183 grill Q8. Sends a test ask (kind `agent-question`, expires in 30 minutes) to the viewer's linked chat accounts through the configured gateway and reports each hop: `AskSmokeTestDto { ok, askId, hops[] { name, ok, detail } }` with hops `settings` (the asks self-check), `link`, `gateway` (trusted, signed), `open`, `outbound` (produced to `channels.outbound`), `receipt` (the gateway's delivery receipt within `waitSeconds`) and `inbound` (manual: press the test message's button). `scripts/antiphon asks smoke-test`; docs/messaging/slack-setup.md. Not open to BYOA keys. |
| GET | `/api/review-workflows/default` | | `WorkflowGraphDto` |
| GET | `/api/review-workflows/steps` | | `WorkflowStepCatalogueDto` `{ steps: [{ run, kind, outputs, chain: { family, default } \| null, acceptsInputs, requiredSteps }], gateDecisions, waitEvents }`. GH-62 S3 step catalogue for the draft editor, built from the server's step registry: every registered step with its contract outputs, chain family and default, whether it accepts `inputs`, and the steps it needs before it; the gate decisions (`approve`, `another-round`, `close`) and the six wait events. |
| GET | `/api/review-workflows/revisions/{id}` | | `WorkflowGraphDto` (the snapshot a run used, or a saved revision) |
| POST | `/api/review-workflows/revisions` | `SaveWorkflowRevisionRequest` `{ scope: 'Instance' \| 'Repository' \| 'NextRound', repositoryKey?, runId?, name, note, graph, baseRevisionId?, force? }` | 201 `WorkflowRevisionSummaryDto` `{ id, hash, name, scope, repositoryKey, note, authorLogin, createdAt }`. GH-62 S2 scoped save: validates the graph again on the server and inserts a new immutable revision; runs already pinned keep theirs. `repositoryKey` is the immutable repository identity `issuer\|id` (as `ReviewSubjects.ProviderRepositoryKey`), required for `Repository` and refused for `Instance`. `name` (≤ 200) replaces the graph's name; `note` (≤ 2,000) is required. Since GH-62 S3 a save may add, remove and rewire nodes and edges (the validator decides); only the entry is fixed: exactly one node runs `Intake` and its id is `intake`, else the diagnostic `workflow_entry_fixed`. A run pinned to the saved graph takes its wait events (push, base-moved, recheck) from that graph's own wait nodes. 422 `{ error: 'workflow_invalid', validation: WorkflowValidationDto }` for an invalid graph (nothing stored), 422 Problem Details for a missing name/note or malformed key, 403 `review_workflow_instance_scope` / `review_workflow_repo_scope` for a repository-restricted session saving instance-wide or outside its grants. Operator allow-list (D-5): when `Review:WorkflowEditors` lists logins (case-insensitive), an `Instance` save by any other viewer is 403 `review_workflow_editor_not_allowed`; empty (default) changes nothing, and `Repository` saves keep the grant rule. Save concurrency: optional `baseRevisionId` is the newest saved revision at that scope when the author started editing (`00000000-0000-0000-0000-000000000000` when the scope had none); if a newer one exists the save is 409 `workflow_save_conflict` and stores nothing, unless `force: true`. Absent, no check. Saves at one scope are serialized, so two saves from the same base have one winner. GH-62 S4: `scope: NextRound` with `runId` saves a revision for that run's next round only (`repositoryKey` and `baseRevisionId` are not used; the repository is the run's). The run detail shows it as `pendingWorkflowRevisionId`, and it becomes the run's pinned revision when the next round starts (a push, or a requested round through `/rounds`): the walk then reloads the graph from `intake`. A same-round iteration keeps its graph, including the Refresh `recheck` that retries a failed run with an unchanged head; the revision stays pending. New runs never use it. 422 when `runId` is missing, 404 for a run outside the viewer's scope, 403 `review_workflow_repo_scope` or `review_workflow_instance_scope` when the run's repository (or, without a repository identity, the instance) is outside the session's grants, 409 `review_run_finished` for a merged or closed run. GitHub #179: a `Repository` or `NextRound` save that drops a node a guard locks (`Review:Layers:Guards:LockNodes`, the org bundle's `lockNodes`) is 400 `review_guard_rejected`. |
| GET | `/api/review-workflows/revisions` | `?scope=Instance\|Repository&repositoryKey=&page=1&pageSize=20` (page size ≤ 100) | `{ items: WorkflowRevisionSummaryDto[], total }`, newest first. A restricted session lists a repository only within its grants (403). |
| POST | `/api/review-workflows/validate` | Raw `WorkflowGraphDto` | `WorkflowValidationDto` (200 for semantic errors, including unknown textual and numeric node kinds; coded 400 for malformed JSON or validation limits) |
| GET | `/api/review-runs/{id}/workflow-policy` | `?revisionId=` (optional; defaults to the run's pin or the embedded workflow for a legacy unpinned run) | `WorkflowPolicyDto`; 404 for a missing run or revision |
| GET | `/api/review-polling` | | `ReviewPollingDto` (design 8.5 Polling). Lists the viewer's repositories and the latest result for each. The running flag and pass timestamps use only those repositories. |
| POST | `/api/review-polling/poll` | | Returns `ReviewPollingDto` after checking configured repositories in the viewer's scope, even when the timer is off. Waits only for a check on the same repository. The 90 s budget leaves completed repository results available. Detailed errors require instance-wide access. |
| GET | `/api/review-triggers` | | GitHub #100. `ReviewTriggerStatusDto`: the Kafka webhook trigger source's state, last message, lag, last error, decode failures, handled, ignored and failed counts by event type, and the polling interval in force. GitHub #322: `refresh` is the refresh workers, apart from the consumer's `lag`: `{ limit, perHostLimit, running, waiting, lanes, oldestWaitingSince, oldestWaitingSeconds, backlogged, done, failed, retried, coalesced, p50Seconds, p95Seconds, utilisation }`. GitHub #321: `lastMessageProducedAt` is when the newest message consumed was produced. Instance-wide access. |
| GET | `/api/review-triggers/repos` | `?state=enrolled\|seen` | GitHub #100 trigger opt-in. Enrolled repositories, or recorded unenrolled ones (`seen`), with topics, custom properties, layer team and how each was enrolled (user or `selector:<org rule>`). |
| PUT | `/api/review-triggers/repos/{repositoryId}/enrollment` | `{ enrolled, repo? }` | Enrols or unenrols a repository; `repo` (`owner/name`) is required for a repository not yet in the catalogue. Anyone with write access to the repo or a member of its layer team. |
| PUT | `/api/review-triggers/repos/{repositoryId}/layer-team` | `{ team }` | Sets the repository's layer team (`org/team`), or restores the CODEOWNERS default with `null`. |
| GET | `/api/review-triggers/caps` | - | GitHub #303: the open cap notices (a reached trigger budget or credential spend cap, and warnings): `[{ id, capKind, scope, key, label, event, threshold, limit, used, window, windowStart, resetsAt, blocked, firstRepo, firstPr, firstRunId, createdAt, skipped: [{ repo, pr, headSha, at }], text }]`. Skipped PRs are those of repositories the viewer can see. |
| POST | `/api/review-triggers/caps/{id}/run-skipped` | - | GitHub #303: reviews each PR a reached trigger budget skipped (that the viewer can see) through the create-run path: `{ started: [{ repo, pr, runId, existing, error }] }`. |
| GET | `/api/review-triggers/decisions` | `?repositoryId=&pr=&runId=&limit=` | Recent trigger decisions (start, ignore, behind, ...) with the deciding rule and reason, newest first; `limit` defaults to 25, at most 100. Scoped to the repositories the viewer can read. |
| GET | `/api/review-triggers/rules/{scope}/{key}` | | The database or configuration rule at a scope (`instance`, `org`, `team`, `repo`, `user`) and its effective settings. |
| GET | `/api/review-triggers/rules/{scope}/{key}/inherited` | | What the scope inherits: effective settings, per-field provenance, locks, `contributions` (the rules of the other layers in the order they apply; an enrolled repo's policy file comes last, after the repo's own rule), the repo policy file layer (`repo` scope) and today's run count, round count and spend (USD) against `maxRunsPerDay`, `maxRoundsPerDay` and `maxUsdPerDay`. |
| GET | `/api/review-triggers/rules/{scope}/{key}/revisions` | | Revision history of the scope's database rule, with actor and time. |
| GET | `/api/review-triggers/rules/{scope}/{key}/overrides` | | Opt-outs from locked fields at this scope (active and removed, newest first), with their reasons. |
| PUT | `/api/review-triggers/rules/{scope}/{key}` | `ReviewTriggerRuleSettings` | Replaces the scope's database settings (start, updates, debounce, locks, selectors, budgets, `paths` entries, `appliesTo`); 400 names the offending field or pattern. |
| DELETE | `/api/review-triggers/rules/{scope}/{key}` | | Removes the scope's database settings; the revision history is kept. |
| GET | `/api/review-context/map` | `?repo=&kind=&limit=` | GitHub #274 and #305. `{ repo, repos, halfLifeDays, minPullRequests, since, truncated, items }`. Within a canonical repo, `pullRequests` counts numbered PRs and distinct unnumbered commit pairs. Runs without a number or a complete pair count separately. |
| PUT | `/api/review-context/map/pins` | `{ repo, kind, key, action }` | GitHub #274: pin or exclude a map item |
| DELETE | `/api/review-context/map/pins` | `?repo=&kind=&key=` | GitHub #274: remove a pin or exclude |
| GET | `/api/review-costs/{view}` | Set `view` to `authors`, `teams` or `repos`. Optional query parameters include `days` or `since`, `team`, `repo`, `bots`, `teamBy`, `rapidMinutes` and `format=json\|csv`. | Review rounds and cost grouped by PR author, team or repository. Rows add up to `total` (GitHub #276). |
| GET | `/api/review-costs/runs/{runId}` | `?teamBy=&rapidMinutes=` | GitHub #276: one pull request's rounds with trigger, cost and findings |
| GET | `/api/review-stats/code-host` | Optional `endpoint` (method, space, normalized route), `caller`, `before` | Review operators only. Returns `observed` since startup, `retained` (latest 8,192), `oldestAt`, `newestAt`, `matched`, `byEndpoint`, `byCaller`, `recent` and `nextBefore`. Both exact filters apply to the groups and history. Times are milliseconds and sizes are body bytes. Pass `nextBefore` as `before` for the next 50 older calls. The exclusive sequence cursor applies only to history on this server process. |
| GET | `/api/review-stats/reconcile` | | GitHub #324. Review operators only. `{ last }`: the last daily reconcile (null before the first): `startedAt`, `finishedAt`, `trigger` (`daily` or `operator`), `tracked`, `checked`, `drifted`, `fixed`, `recorded` (read for the first time), `failed`, `left` (over `MaxPullRequests`) and `items`, one per pull request that drifted or failed: `{ repo, pr, runId, drift[], action, error }`. `action` is `refreshed`, `none` or `failed`. |
| POST | `/api/review-stats/reconcile` | | GitHub #324. Review operators only. Runs a reconcile pass now (it waits for one already running) and returns its report. |
| GET | `/api/review-stats/teams/{org}/{team}` | `?days=&since=&until=` | GitHub #298: a team's review stats over the period (default the 7 days to now) and the period before: `{ kind, target, current, previous, link, truncated }`; see [stats-digests.md](stats-digests.md) |
| GET | `/api/review-stats/checks` | `?team=&repo=&days=&since=&until=` | GitHub #358: each check's selection, reviewer spend, findings, outcomes and value over the period, with the period before: `{ since, until, team, repo, runs, reviewerCostUsd, unattributedCostUsd, checks, groups, truncated }`; see [stats-digests.md](stats-digests.md#check-value-github-358) |
| GET | `/api/review-stats/replies` | `?team=&repo=&days=&since=&until=` | GitHub #388: how the replies on finding threads were read, per list of outcomes and first model: `{ since, until, team, repo, groups: [{ optionSet, provider, model, replies, checked, escalated, judged, agreed, fixedFlipped, judgeFailed, escalationRate, agreementRate }], truncated }`; see [stats-digests.md](stats-digests.md#how-replies-were-read-github-388) |
| GET | `/api/review-stats/people/{login}` | `?days=&since=&until=` (`me` is the viewer) | GitHub #298: a person's review stats, with the gates they handled and their team's medians |
| POST | `/api/review-triggers/explain` | `{ repo, pr }` or `{ repo, facts }` | Runs the trigger resolver for a PR (or what-if facts) and returns the decision, per-field provenance, locks and opt-outs, and the per-file table (first 200 files) with the deciding file per field. For a PR with a resolved repository identity, `approvalEvents` contains up to 25 retained `ReviewTriggerDecisionSummary` rows visible to the viewer for that repository and PR across heads, ordered by `createdAt` then `id` descending. Includes ignored approvals and dismissals with their recorded result and reason. An empty history returns `[]`. Hypothetical facts and unresolved identities omit the field. GitHub #397: `requests` holds `teamRequest`, `codeOwnersRequest` and `mention`, each `{ result, reason, decidingRule }`: what a listed team's review request added by hand, one GitHub makes from CODEOWNERS, and a comment that mentions the bot would do, from a person with write access. `requests.startLock` is text, present when a lock makes a narrower rule's `start` count for nothing. With hypothetical facts the bot's team membership is not checked. |
| GET | `/api/review-triggers/coverage` | `?since=&kind=` | Event coverage report: grouped counts of `unrecognised`, `fallback_poll`, `missed` and `late` notes with first/last seen, the share of fallback polls that found a change, and up to three samples. Instance-wide access. |
| GET | `/api/review-layers` | | GitHub #177. The configured layer bundles (org, teams, facets) with their pins (locked commit, upstream now, watched source state, re-merge proposal and whether a re-merge was requested), every override item with its drift state (`current`, `drifted-clean`, `drifted-touched`, `conflict`, `unlocked`), and a `proposedLock` for a bundle with no lock or only untouched-part drift. Each bundle has its configured `ref` and its `sha`, the commit it was read at (a floating `Ref` is resolved to its commit, never stamped as the branch name). Reviews read access. |
| POST | `/api/review-layers/check` | | GitHub #177. Re-reads the bundles and upstreams now and returns the same report as `GET /api/review-layers`. Reviews read access. |
| GET | `/api/review-workflow-overlay/remerge` | | CARD-2164. `WorkflowOverlayRemergeDto { open, conflicts, currentOverlay, proposal, parts, confidence, model, mergeMethod, fromSha, toSha, overlayHash, reasons }`: the instance workflow overlay's re-merge gate after the embedded default moved. Runs keep the last good graph until it is accepted. Instance access; `no-store`. |
| POST | `/api/review-workflow-overlay/remerge/accept` | `ReviewSourceDecisionRequest { toSha, note?, draft? }` | CARD-2164. Accepts the proposed re-merge (or `draft`) for the default hash `toSha`, stores the merged graph and returns the gate. 409 `review_overlay_remerge_not_open` or `review_overlay_remerge_base_moved`; 422 `review_overlay_remerge_invalid` when the draft conflicts, breaks an instance lock or does not validate. Instance access. |
| POST | `/api/review-workflow-overlay/remerge/reject` | `ReviewSourceDecisionRequest { toSha, note?, draft? }` | CARD-2164. Records the re-merge for the default hash `toSha` as rejected (actor, note) and returns the gate. 409 `review_overlay_remerge_not_open` or `review_overlay_remerge_base_moved`. Instance access. |
| GET | `/api/review-artifacts/status` | | GitHub #134. `ReviewArtifactStatusDto`: `store`, `enabled` (capture on), `pruneSupported`, `pruneEnabled`, `pruneInterval`, `retentionDays`, `maxTotalBytes` (0: no cap), `runCount`, `totalBytes` (as stored), `fileCount`, `oldestDate`, `freeBytes` and `volumeBytes` (file store only, else null), `lowSpaceFreeBytes`, `lowSpace` (free space below the threshold), `lastPrune` (the last deleting pass since startup, or null) and `detail` when the store cannot prune. Instance-wide access. `Cache-Control: no-store`. |
| POST | `/api/review-artifacts/prune` | Optional query `dryRun` (default `true`) | GitHub #134. `ReviewArtifactPruneResultDto`: runs one prune pass of finished runs (retention, then `Review:Artifacts:MaxTotalBytes`). With `dryRun=true`, nothing is deleted and `runs` previews what would go, with `totalBytesAfter` projected. With `dryRun=false`, the pass deletes. Fields: `dryRun`, `supported`, `store`, `startedAt`, `completedAt`, `retentionDays`, `maxTotalBytes`, `runsScanned`, `openRunsKept`, `totalBytesBefore`, `totalBytesAfter`, `runsDeleted`, `filesDeleted`, `bytesFreed`, `failures`, `detail` and `runs[]` `{ runId, reason: retention\|cap, basis: run-finished\|dated-path, finishedAt, oldestDate, bytes, files, filesDeleted, bytesFreed, kept, error }`. Open runs are never listed. Returns 422 for a `dryRun` that is not `true` or `false`. Instance-wide access. |
| GET | `/api/review-sources` | | GitHub #68. `ReviewSourceStatusDto[]`: each `Review:Sources` entry's upstream state (`current`, `moved`, `not-watched`, `error`), with the files changed under its path and their diff when moved. GitHub #119: `mode` (`checks`, `instructions` or `watch`), `outputs` `{ checks[], instructions[] }` (what the source declares as converted from it), `flagged` (the same outputs while the source is `moved`, else empty: a move flags exactly those) and `draft` `{ upstreamSha, text, chain, model, costUsd, at }` or null. A `moved` source is an open gate for accept or reject. Instance-wide access. GitHub #182: the vendored grill-with-ui skill is listed too (source `grill-with-ui`, mode `watch`, pinned at `server/ThirdParty/grill-with-ui/pin.json`, `CardGrill:Upstream:Watch`); `GET /api/card-grill/upstream` classifies its changes and proposes the pin bump. |
| POST | `/api/review-sources/check` | | GitHub #68. Checks every source now and returns the same list. GitHub #165 follow-up: it also reads the running eval evidence of re-merge pull requests (`Review:Layers:MergeEvidence`), posting each comparison that is scored and deciding a merge that waited for it. |
| POST | `/api/review-sources/{name}/draft` | | GitHub #119. Has the completion chain named by `Review:SourceDraftChain` draft the changes a moved source's upstream diff implies for its declared outputs (the conversion rules of GitHub #70), and keeps the draft on the source's status for the gate. Returns `ReviewSourceDraftDto` `{ upstreamSha, text, chain, model, costUsd, at }`. Nothing is written to the converted files. 409 `review_source_draft_disabled` when no chain is set or it is not configured, `review_source_not_moved`, `review_source_not_watched`, or `review_source_draft_failed`. Instance-wide access. GitHub #174/#68: for a watched layer upstream (mode `layer`) it runs the agent re-merge instead: the draft adds `method` (`agent-remerge`), `mergeMethod` (`agent` or `lock-refresh`), `confidence`, `conflicts`, `gate` (`auto-approved` or `human`), `reasons`, `items` (per override: file, kind, drift state, changed parts, rationale), `guardHits`, `diffLines`, `commits`, `files`, `oldHash`/`newHash` and, with `Review:Layers:MergeDelivery: pull-request`, `pullRequestNumber`, `pullRequestUrl`, `branch`, `reviewRunId` and `delivery`. GitHub #165 follow-up: with `Review:Layers:MergeEvidence`, `evidence { state (running, attached, failed), suite, variant, baselineEvalId, candidateEvalId, decision, summary, reasons, posted, holdsMerge, problem }`: the layer at the pull request's head against the current pin on `Review:Layers:EvidenceSuite`, posted on the pull request once scored; an approved re-merge holds its merge until then and merges only with no regression. |
| POST | `/api/review-sources/{name}/accept` | `{ toSha, note?, draft? }` | GitHub #68. Accepts a watched source's upstream commit: `toSha` must be the commit the watcher reports as moved. The source's effective pin moves there while its configured `Sha` is unchanged, and the decision (who, when, old and new SHA, changed paths, note) is recorded. GitHub #119: `draft` is the conversion as the person edited or wrote it; absent, the agent's draft is recorded as proposed. The decision also records the flagged outputs. 409 `review_source_not_watched` or `review_source_not_moved`. GitHub #68: for a layer re-merge delivered as a pull request, accepting merges that pull request (best effort; the note says what happened) and the decision records the merge (method, model, confidence, old and new hash, pull request). |
| POST | `/api/review-sources/{name}/reject` | `{ toSha, note? }` | GitHub #68. Records that the upstream commit was looked at and not taken: the watcher reports it as `rejected` until a newer commit arrives. |
| GET | `/api/review-sources/{name}/history` | | GitHub #68. The source's accept and reject decisions, newest first. GitHub #119: each also has `flaggedOutputs` (`check:<id>`, `instructions:<file>`), `draft` and `draftOrigin` (`proposed`, `edited` or `manual`), null on older rows. GitHub #68: a layer re-merge decision also has `mergeMethod` (`agent` or `lock-refresh`), `mergeModel`, `mergeConfidence`, `oldHash` and `newHash` (the layer's files before and after) and `pullRequestUrl`; `actor` is the approver (`antiphon:agent-remerge` when the gate passed without a person). |
| GET | `/api/review-evals/suites` | | GitHub #94. `[{ suite, cases[] }]` from `Review:EvalSuitesPath`. Instance-wide access. |
| GET | `/api/review-evals/suites/{suite}/validate` | | GitHub #207. Checks a suite without running it: reads every case file and reports `{ suite, valid, caseCount, invalid, warnings, cases: [{ case, file, valid, errors: [{ field, message }], warnings: [{ field, message }] }] }`. An error is what a start would refuse: a file that does not parse, a bad case name, a field error (an unknown `minSeverity`, `placement` or `statusIn` status, a `pattern` that is not a regular expression, `minPhrases` without or beyond `anyPhrases`, a location with no file or lines, a score bound outside 1 to 5) or a CLI profile it would not run. A warning is a field the case format does not know (a run ignores it) or a case with no expectations (it always passes; GitHub #387: or a `replyIntent` case with no judged reply). Nothing is run or stored. Instance-wide access; 404 for a suite with no folder, 422 for a bad suite name. `Cache-Control: no-store`. |
| POST | `/api/review-evals/suites/{suite}/import` | `{ runId, case, overwrite? }` | GitHub #94. Writes `<suite>/<case>.yaml` from a past run's labelled outcomes: findings fixed, will-fix or accepted, and other reviewers' findings (#64), become `mustFind` (file, line window of 5, severity); dismissed ones become `mustNotPost`. 409 `review_eval_case_exists` without `overwrite`; 422 when the run has nothing labelled. Instance-wide access. |
| POST | `/api/review-evals/runs` | `{ suite, modelCache?, policyOverrides? }` (`policyOverrides`, GitHub #160: every case run's policy overrides, checked against every case's repo before any run starts) | GitHub #94. 202 `{ evalId, suite, cases: [{ case, runId }] }`: one dry run per case. `modelCache` (GitHub #118: `use`, `refresh`, `bypass`) applies to every case run; any other value is a 422. GitHub #165: the body also takes `variant?` and `repeats?`. `variant` (a stored variant's name or id) is applied to every case run alone; the request's own `modelCache`, `credentialProfile` and `policyOverrides` win over the variant's, the variant's `workflowRevisionId` and `cliProfile` win over the case's. `repeats` (1 to 10, default 1) runs each case that many times; each repeat past the first is its own model-call cache entry (GitHub #294: `evalRepeat` in the key), so under `use` the repeats are real samples and a re-run of the eval replays them, except reviewer calls in a shared session (GitHub #270), which are never cached and run again each time. 202 adds `variant` and each case's `repeat`. Each case run carries its labels: `eval { evalId, suite, case, variant, repeat }` on the run DTO, `antiphon.eval.id|suite|case|variant|repeat` on its trace root span (#112, #125), and `eval` in its `review.run.*` events (#106). 404 for an unknown variant. GitHub #207: `cases` (case names; null or empty runs the whole suite) runs only those cases, so one case is re-run without a one-case suite, and `caseRepeats` (`{ "<case>": n }`, 1 to 10) repeats a named case n times in place of `repeats`; an unknown case, or a `caseRepeats` entry for a case not run, is 422 before any run is created. The eval's score, list headline and comparisons cover the cases it ran. GitHub #387: a `replyIntent` case starts no review run, so its `runId` is null; 422 when its decision chain is not configured. GitHub #294: `modelCacheRefresh` (node ids such as `reviewer`) re-samples only those nodes; `?preview=true` answers 200 with the runs it would make and a `cache` estimate (expected hits, misses and cost from each case's latest earlier run) and makes none; the 202 carries the same `cache`. |
| GET | `/api/review-evals/activation` | | CARD-2183. Activation holds newest first. Each row has `id`, `source`, `suite`, `baselineEvalId`, `candidateEvalId`, `state`, `reason`, `liveHash`, `candidateHash`, and `at`. Requires instance-wide review access. `Cache-Control: no-store`. |
| GET | `/api/review-evals/runs` | Optional query `suite`, `variant`, `limit` (default 25, at most 100) | GitHub #165. The most recently started evals, local and imported, newest first: `[{ evalId, suite, variant, imported, source, startedAt, status (running, done, imported), runs, runsDone, repeats, costUsd, passed, failed, recall, noise, casesChanged }]` (the headline score is null when the suite no longer reads; GitHub #206: it is scored against the cases as each eval started, and `casesChanged` counts the case files edited since). Instance-wide access. `Cache-Control: no-store`. |
| GET | `/api/review-evals/compare` | Required query `evals=a,b,c` (2 to 12 evals of one suite, local or imported) | GitHub #165. Variants by case: `columns[]` (one per eval: `label` (the variant, `import <source>`, or the eval id), `repeats`, `passed`/`scored`, and `recall`, `mustNotPostFailures`, `noise`, `costUsd` per repeat over the suite as `{ mean, min, max, n }`), `cases[]` with a `cell` per eval (the same measures over its repeats of the case, and each run) and `expectations[]` with each eval's `outcomes` (`passed`/`total` and per run `hits` with `detail` and the matched `findingKey`). GitHub #173 follow-up: columns, cells and runs also carry `reviewers` (the reviewer calls, model turns, tool calls, calls that ran the `api` tool loop, tokens split into uncached input, cache write, cache read and output, and cost), so the CLI-vs-API A/B repeats in an eval. GitHub #387: with `replyIntent` cases, columns and cells carry `replyIntent { accuracy, wrongCloses, calibration, costPerCallUsd, latencySeconds, judged, mustStayOpen, confusion: [{ expected, answered, count, right }] }` (the first five as `{ mean, min, max, n }` per repeat, `confusion` summed over the repeats). 422 for fewer than two evals or evals of different suites. |
| GET | `/api/review-evals/compare/trace-diff` | Required query `evals=a,b,c` | GitHub #165. The #130 trace diff beyond two runs: per case, each eval's first run of it aligned by (iteration, node id, item key): `diff { runIds, nodes: [{ iteration, nodeId, itemKey, kind, changed, sides[] }], same, changed, inputTokens[], outputTokens[], costUsd[] }`. `changed` names the fields any side differs in and `missing` when a run lacks the node; an imported eval has no stored trace (null sides). |
| GET | `/api/review-evals/variants` | | GitHub #165. Every named variant, newest revision of each (see `POST`). Instance-wide access. |
| GET | `/api/review-evals/variants/{name}` | | GitHub #165. One named variant by name or id; 404 when there is none. |
| POST | `/api/review-evals/variants` | `{ name, description?, expectedRevision?, checksFolder?, checkIds?, policyOverrides?, decisionChain?, completionChain?, reviewers? { categories, paths, chainFallback }, workflowRevisionId?, cliProfile?, credentialProfile?, modelCache?, reviewerTransport?, reviewerToolLoop?, reviewerSession?, contextPrefetchMode?, contextPrefetchGroupTokens?, contextPrefetchMinPullRequests?, contextPrefetchPlacement?, contextPrefetchEvidence?, contextPrefetchMaxItemsPerGroup?, contextPlanSharedTokens? }` | GitHub #165. Named eval variants, one row each with a revision bumped on every write (`expectedRevision` set: a write over any other revision is 409 `review_eval_variant_changed`). Checked on save: the cache directive, the CLI profile, the checks folder (an existing absolute folder on the server), the chains (configured), the reviewer routes (the `Review:Reviewers` checks), the policy overrides' schema, and the reviewer transport (GitHub #173), `api` tool loop (`off`, `plan`, `on`; GitHub #173 follow-up) and reviewer session (`per-group`, `shared`; GitHub #270; `fork`, GitHub #342); repo-bound checks run for each case at start. The check set, chains and reviewer routing are stored on each case run (`RunOverrides`) and read by that run alone. Instance-wide access. |
| PUT | `/api/review-evals/variants/{name}` | As for `POST` | GitHub #165. Changes the named variant, as its next revision (`expectedRevision` as for `POST`). |
| DELETE | `/api/review-evals/variants/{name}` | | GitHub #165. Deletes the named variant; 204. |
| POST | `/api/review-evals/imports` | `{ bundle, variant?, source? }` (`bundle`: an eval artifact bundle, as `GET .../artifacts` exports it) | GitHub #165. Imports a run made elsewhere (another engine version or instance) into a new eval of its own: listed, scored (`GET /runs/{evalId}`) and compared beside local evals. 200 `{ evalId, suite, variant, source, cases, score }`. 422 when the bundle's suite is unknown here or names none of its cases. |
| POST | `/api/review-evals/layer-candidates` | `{ layer, name?, repo?, path?, ref?, sha?, suite?, variant?, modelCache?, repeats?, description? }` | GitHub #165 follow-up. A layer bundle at a ref (the org, a team or a facet layer at a branch or commit of its bundle repo, or another repo or folder) against the current pin, before the bundle pull request merges: stores the variant `bundles: [{ layer, name, repo, path, ref, sha }]` (`variant` defaults to `layer-<layer>[-<name>]-<sha12 or ref>`), then starts `suite` (default `Review:Layers:EvidenceSuite`, `golden`) twice with `modelCache` (default `use`): as configured and with the variant. 202 `{ variant, suite, candidate, baselineEvalId, candidateEvalId, compare, result }`. 422 for a candidate naming no known layer or nothing to read, an empty suite or bad repeats; checks as for `POST /variants` and `POST /runs`. Instance-wide access. |
| GET | `/api/review-evals/layer-candidates/{evalId}` | Required query `baseline` (the current pin's eval) | GitHub #165 follow-up. The candidate eval against the current pin's: `{ suite, baselineEvalId, candidateEvalId, pending, decision, reasons, variants, cases, summary, markdown }`. `decision` is null while a case run of either is pending, then `regressed` (a must-find or must-not-post that held at the current pin fails with the candidate, or a case was not scored with it) or `no-regression`; `variants` a row per side, `cases` a row per case with the expectations that regressed or improved, `markdown` the table a re-merge pull request gets as evidence. 422 without `baseline` or for evals of different suites. Instance-wide access. `Cache-Control: no-store`. |
| GET | `/api/review-evals/runs/{evalId}/artifacts` | | Versioned eval artifact bundle from retained case states. Requires instance-wide access. Returns 404 if no captured case is available. |
| POST | `/api/review-evals/replay` | Eval artifact bundle from the GET route | Grades the captured state against the current suite and returns `ReviewEvalScore`. Requires instance-wide access. No model call, dry run or stored row, so a BYOA key needs `experiments.read` (GitHub #167). |
| POST | `/api/review-evals/compare-packs` | `{ shared, unitsPerCheck }` with two eval artifact bundles | Replays both modes against the same suite and returns per-case findings, matches, scores and pack sizes plus per-case and overall recall, precision, usage and cost. Requires instance-wide access and complete bundles with pack evidence. No model call; BYOA `experiments.read` (GitHub #167). `Cache-Control: no-store`. |
| POST | `/api/review-routing/plan` | Optional `{ checkIds?, categories?, repo?, grouping?, prefixTokens?, outputTokens? }` | GitHub #153. `ReviewGroupPlanResponse`: the projected reviewer groups of a check set (the instance catalogue, seeds and instance checks, narrowed by `checkIds` or `categories`; every active check when both are empty) under the effective policy for `repo` (else the instance policy), planned for every routed grouping (`split`, `absorb`, `merge`; `effectiveGrouping` is the policy's own). Each plan lists its groups (`key`, `checkIds`, `categories`, `routedFrom`, `tier`, `route`, `chainFallback`, `provider`, `model`, token estimate) with `estimatedCostUsd` from the GitHub #152 price table (`Review:Providers:<provider>:Prices:<model>`, else the `*` row; null and counted in `unpricedGroups` when no row prices the model, as for delegation reviewers), and the plan total (null when any group is unpriced; `pricedCostUsd` sums the priced ones). The estimate is `prefixTokens` (default `Review:Policy:PackDiffTokenBudget`) plus each group's suffix tokens in and `outputTokens` (default 2000) out; it never calls a model. `problems` lists unknown check ids, unconfigured tiers or chains and catalogue parse errors. Instance-wide access. `Cache-Control: no-store`. |
| GET | `/api/review-evals/runs/{evalId}` | Optional query `baseline`, `expectations` (`snapshot`, the default, or `current`) | GitHub #94. `ReviewEvalScore`: per case pass or fail per expectation, recall, noise and cost (`costUsd` spent and, GitHub #118, `savedUsd` served from the model-call cache, also totalled); with `baseline`, the regressions and improvements. GitHub #136: `cacheMisses { misses, reasons: [{ reason, count }], summary }`, the model-cache misses by the key component each differed in (`38 misses: 30 pack.suffix, 8 cli.version`). GitHub #206: scored against each case as the eval started (each case run keeps the case file's text and hash; an import keeps the suite it was graded against), so editing a case never changes a past eval or a baseline comparison; per case `expectations`, `caseHash` and `caseChanged`, totals `expectations` and `casesChanged`; `expectations=current` re-scores both evals against the files now (another value is 422). Per case `postedBasis`: `placement` when the run could not post (every eval run is a dry run; a Local commit pair's host takes no reviews), so `mustFind`, `mustNotPost`, `mustNotSuggest`, `maxPosted` and `noise` count inline or summary placements as posted and below-bar as not; `posted` otherwise (and for runs whose findings recorded no placement). GitHub #207: the case format adds any-of phrases (`anyPhrases`, `minPhrases`, `pattern`), several `locations` per expectation, gate and outcome expectations (`needsHuman`, `humanReasonsInclude`, `humanReasonsExclude`, `botApproves`, `statusIn`), `categoriesExclude`, `changeKindIn`, blast-radius bounds (`externalContractAtMost: 3`, `reachAtLeast`, ...), `candidatesInclude`, and soft expectations (`soft: true` on an item, or a `softExpect` block): a soft check has `soft: true` and its expectation starts `soft: `; it is reported but not counted in `passed`, `recall`, placement or an A/B gate, and each case counts `softFailed`. With `expectations=current` an eval that kept snapshots scores the cases it ran against their files now (not cases added since). GitHub #212: a GitHub case's `baseSha`/`headSha` pin the range its runs review (as a Local case's do) instead of the pull request's current head, whether or not the PR has since moved, merged or closed; a pin that is not a commit SHA, or a `baseSha` without `headSha`, refuses the suite. Per case `reviewedHeadSha` (the head the run reviewed), `pullRequestHeadSha` (the PR's head when the run started) and `headMoved` (a case pinning `headSha` whose PR head had moved from it), the total `headsMoved`, and a `reviews the pinned head <sha>` check that fails with `head moved since the case was written` when the run reviewed another head (a run started before pins were honoured). GitHub #387: a `replyIntent` case has `replyIntent { answers: [{ reply, author, expected, reading, right, mustStayOpen, wrongClose }], calls, figures }`, and the eval `replyIntent` its figures over all of them; such a case has no trace, so trace diffs and artifact bundles leave it out. |
| GET | `/api/review-evals/runs/{evalId}/trace-diff` | Required query `baseline` (another eval id) | GitHub #130. Per case, the eval's run against the baseline eval's run for that case: node executions (the node spans of each run's #112 trace) aligned by (iteration, node id, item key), each row with `change` (`Same`, `Changed`, `RunOnly`, `BaselineOnly`), the `changed` fields (status, outcome, provider, model, tokens, cost, duration, execution count), both sides (with `spanId` into the run's trace; Prompt usage from its chain calls) and run-minus-baseline deltas; nodes present in one run only are listed with that side alone. Case `state` is `compared`, `run-missing` or `baseline-missing`. Durations count as changed only past 20% and one second. Instance-wide access, then each run through the read scope. `Cache-Control: no-store`. 404 for an unknown eval; 422 without `baseline`. GitHub #136: `cacheMisses` and `baselineCacheMisses`, each eval's cache misses by reason. |
| GET | `/api/review-me` | | `ReviewViewerDto`. With sign-in on (`Review:Auth:Mode` GitHub or Oidc), the signed-in login: the GitHub login, or the login an OIDC binding links (CARD-2188). With it off, the server resolves the viewer from `Review:DefaultViewerLogin`. The `X-Review-Viewer` header may override that login when `Review:AllowViewerHeader` is true. This defaults to enabled in Development and can be explicitly enabled in other environments. Mutations record this viewer as the actor. `maySaveInstanceWorkflow` is false when the viewer is repository-restricted or off a non-empty `Review:WorkflowEditors` list; the Workflow tab then disables the all-repositories save scope. `traceViewerUrl` (GitHub #124) is `Review:Trace:ViewerUrl`, the external trace viewer's URL template with `{traceId}` unfilled, or absent when none is configured; the Trace tab fills it with the run's trace id. GitHub #97: `identity` is the name before mapping and `loginSource` is the step that produced `login`: `user` (a login this viewer saved), `override`, `resolver`, `rule`, `identity`, `code-host sign-in`, `OIDC sign-in`, or `byoa key`. |
| GET | `/api/me/identities` | | The signed-in viewer's own saved code-host logins: `{ identity, canEdit, items: [{ host, login, updatedAt }] }`. `canEdit` is true for sources `user`, `override`, `resolver`, `rule` and `identity`. GitHub sign-in, OIDC sign-in and a BYOA key get `canEdit` false and empty `items`. `Cache-Control: no-store`. Not open to BYOA keys. |
| PUT | `/api/me/identities` | `{ host?, login?, identity }` | Saves or clears this viewer's login. CARD-2933: `identity` is the identity the editor showed, required for saving and clearing wherever the viewer can edit (400 `identity_required` when missing or blank); another signed-in identity is 409 `identity_changed` and nothing is stored or cleared. An omitted host is `Review:Identity:DefaultHost`; only `github` is accepted (400 `identity_host_unsupported` otherwise). `login` is 1 to 39 letters, digits or single hyphens (400 `identity_login_invalid`); null, missing or whitespace clears the row. GitHub sign-in is 409 `identity_login_from_code_host`. A BYOA key, OIDC sign-in, and any other source that cannot edit, is 403 `identity_login_not_for_byoa`. Returns the same document as GET. Body limit 4 KB. `Cache-Control: no-store`. Not open to BYOA keys. |
| GET | `/api/review-auth/status` | | `{ mode: 'None' \| 'GitHub' \| 'Oidc', signedIn, login, displayName, gatewayMode }`. `gatewayMode` is the resolved `Byoa:Gateway:Mode` (`direct`, `sign-in` or `header-identity`). GitHub #223: while it is `header-identity`, the UI reloads the current page once on a 401 that is not `sign_in_required`. Always open. |
| GET | `/api/review-auth/login` | Optional `?returnUrl=` | 302 to GitHub's authorize page, with a one-time state in a 10-minute cookie. In `Oidc` mode, 302 to the provider's authorize endpoint with the attempt in the `antiphon.review.oidc-state` cookie (HttpOnly, SameSite=Lax, path `/api/review-auth`, 10 minutes), or a 502 `Sign-in unavailable` page naming a reason code. 404 while sign-in is off. Always open. |
| GET | `/api/review-auth/callback` | `?code=&state=`, or `?error=` on cancellation | Checks the state, reads the login and sets the session cookie (302 to `returnUrl`, a path on this site). HTML responses include 400 for cancellation or invalid state, 403 when the person may not sign in, 404 while sign-in is off and 502 when GitHub fails. In `Oidc` mode the attempt is consumed before any token exchange: 400 `Sign-in expired` (`state-expired`) or `Sign-in cancelled`, 403 `No access` with `Cache-Control: no-store` (`no-login`, `no-access`, `admission-refused`), 502 `Sign-in failed` otherwise; pages show only the reason code. Always open. |
| POST | `/api/review-auth/logout` | | Clears the session and answers with a "Signed out" page. Always open. |

The Workflow tab submits its local editor draft as the raw graph to
`POST /api/review-workflows/validate`. The response describes that candidate. Clients read the
pinned workflow and effective policy through the revision and policy endpoints.
Publish input edits use a `params.inputs` array of producer node IDs. Choosing default input
lookup removes the parameter.
The local VerifyFindings timeout uses positive whole seconds in `params.timeout`. Runtime deadline
limits and enforcement require server support. Legacy string values on wait nodes retain their
existing informational meaning.
The draft comparison uses the graph returned by the revision read as its baseline. Legacy unpinned
runs use the embedded workflow as the baseline.

With sign-in on, `/api` and `/hubs` require the `antiphon.review.session` cookie except for the sign-in routes, `/api/version` and the task-authenticated pack read described below. The browser handles **401** `{ error: 'sign_in_required', title, signInUrl }` by opening `signInUrl` with `returnUrl` set to the current page. GitHub #223: a 401 that is not that JSON, while `gatewayMode` is `header-identity`, reloads the current path, query and hash once (the gateway's own login redirect) and then shows "Your session expired, sign in again".

A repository-restricted GitHub session can read and change review runs in its granted repositories.
Run lists, KPIs and queue entries use the same grant. Queue entries and mutation responses show
the pinned gate decisions only for in-scope runs. A stored revision is readable through either
workflow route when any in-scope run pins it; a saved revision is also readable when it is instance-wide or
saved on a granted repository. Fresh intake (manual and polling, new runs only) pins the newest saved
revision of the run's repository identity, else the newest instance-wide one, else the embedded default. For every route below, a denied ID yields the same
`404` Problem Details as a missing ID for that route. The response body has code `not_found`, and
the correlation ID is in the response header. Gate decision rules such as author exclusion apply
after repository admission. Standalone mode and instance-wide GitHub logins can access every repo.

The delegated reviewer reads a long pack using `X-Antiphon-Task-Token` from its launch environment.
The server resolves the token to the task's persisted reviewer attempt before checking the requested
run, iteration and group. The task, reviewer node and session must be active. The brief carries the
fetch path and the environment variable name. Task credentials authorize this pack route only.

| Route | Data loaded | Grant checked before load | Missing and denied IDs masked |
|---|---|---|---|
| `GET /api/review-runs/{id}` | Run, subject, iterations, executions, gates and pin | Yes | Yes |
| `GET /api/review-runs/{id}/executions/{executionId}/summary` | A bounded page of one execution's stored summary | Yes | Yes |
| `GET /api/review-runs/{id}/executions/{executionId}/output` | One execution's stored output, redacted and capped (GitHub #167) | Yes | Yes |
| `GET /api/review-runs/{id}/executions/{executionId}/artifacts[/{part}]` | One execution's raw parts: the pack, the reviewer task brief and answer | Yes | Yes |
| `GET /api/review-runs/{id}/executions/{executionId}/calls[/{callId}]` | One execution's model-call records (GitHub #171) | Yes | Yes |
| `GET /api/review-runs/{id}/nodes/{executionId}/cache` | One execution's cache status, key manifest and kept reason; for a miss, up to 5 earlier executions of the same node and item on the same repository and PR (each shown only when its run is in scope); for a hit, the entry and its origin run (named only when in scope) | Yes | Yes |
| `GET /api/review-runs/{id}/trace` | Run, subject, iterations, executions and gates, exported as one trace; with `sessions=true`, also the run's reviewer task session transcripts (GitHub #127) and one-shot reviewers' retained transcripts (GitHub #147) | Yes | Yes |
| `GET /api/review-runs/{id}/executions/{executionId}/trace` | One execution's retained attempts and transcripts as a trace (GitHub #147) | Yes | Yes |
| `GET /api/review-evals/activation` | Activation holds, newest first, with suite, eval IDs, state, reason, and hashes | Yes: instance-wide access | Yes |
| `GET /api/review-evals/runs/{evalId}/trace-diff` | Two evals' case runs (subject, iterations, executions), aligned node by node | Yes: instance-wide access, then each run through the viewer's scope | Yes |
| `GET /api/review-artifacts/status` | The artifact store's per-run sizes across every repository, and the volume's free space | Yes: instance-wide access | Not applicable |
| `POST /api/review-artifacts/prune` | The artifact store's per-run sizes, and each stored run's status and last update, across every repository | Yes: instance-wide access | Not applicable |
| `GET /api/review-runs/{id}/findings` | Run, findings and response history | Yes | Yes |
| `GET /api/review-runs/{id}/packs/{iteration}/{group}` | Context pack for the run, iteration and group | Yes | Yes |
| `GET /api/agent-tasks/{id}` | Reviewer task detail including its goal, result and events | Yes, via its stored run binding | Yes |
| `GET /api/review-runs/{id}/workflow-policy` | Run's repository and pinned or requested revision | Yes | Yes |
| `GET /api/review-workflows/revisions/{id}` | Revision referenced by an in-scope run | Yes | Yes |
| `GET /api/review-workflows/steps` | The static step registry only: no run, repository or revision data | Not applicable | Not applicable |
| `POST /api/review-runs/{id}/refresh` | Run, subject, iterations and executions before code-host refresh | Yes | Yes |
| `POST /api/review-runs/{id}/fix-check` | Run, subject, iterations, executions and finding history before checking fixes | Yes | Yes |
| `POST /api/review-runs/{id}/rounds` | Run, subject, iterations and executions before starting a round | Yes | Yes |
| `POST /api/review-runs/{id}/pause` | Run and subject before changing the PR's pause | Yes | Yes |
| `POST /api/review-runs/{id}/resume` | Run and subject before changing the PR's pause | Yes | Yes |
| `PUT /api/review-runs/{id}/ignore` | Run summary before recording the viewer's ignore of its PR (GitHub #344) | Yes | Yes |
| `DELETE /api/review-runs/{id}/ignore` | Run summary before removing the viewer's ignore of its PR (GitHub #344) | Yes | Yes |
| `POST /api/review-runs/{id}/visit` | Run summary before recording that the viewer has its PR's review open | Yes | Yes |
| `POST /api/review-runs/{id}/responses` | Run, supplied findings and response history | Yes | Yes |
| `POST /api/review-findings/{id}/responses` | Finding, response history and parent run | Yes | Yes |
| `POST /api/review-findings/{id}/events/{eventId}/intent` | Finding, response history, parent run and its learn signals | Yes | Yes |
| `POST /api/review-findings/{id}/fix-verdict` | Finding, response history, parent run and its fix-check executions | Yes | Yes |
| `POST /api/review-gates/{id}/assign` | Gate, passes, parent run and pin | Yes | Yes |
| `POST /api/review-gates/{id}/pass` | Gate, passes, parent run and pin | Yes | Yes |
| `POST /api/review-gates/{id}/nudge` | Gate, parent run and its subject (the open gate as the viewer's queue reads it) | Yes | Yes |
| `POST /api/review-gates/{id}/decision` | Gate, passes, parent run, executions and pin | Yes | Yes |
| `POST /api/review-gates/{id}/undo` | Gate, parent run, executions and pin | Yes | Yes |

Validation checks the submitted graph against the server's registered work and chain capabilities.
It adds located errors for invalid kinds, unknown steps, kind mismatches, child-only reviewer routes,
invalid or unsupported input bindings, unavailable producers, unknown chains, unsupported outputs,
and ambiguous routes. Warnings such as a missing description leave `valid` true.

Validation boundary failures use the same `400` Problem Details fields (`type`, `title`, `status`,
`detail`, `traceId`, and `code`):

| Code | Trigger |
|---|---|
| `invalid_workflow_json` | Invalid JSON, including nesting beyond the JSON parser's limit |
| `bad_request` | An invalid graph shape or duplicate JSON key |
| `workflow_graph_limit` | Too many nodes, edges, sections or JSON values, or text beyond the per-value limit |
| `workflow_parameter_limit` | Parameter nesting beyond the candidate limit |
| `workflow_diagnostic_limit` | More than 100 validation diagnostics |

An executor-walked gate follows an approval edge for `Approve`. `AnotherRound` starts an iteration
at the workflow entry, and `Close` ends the run. These two decisions require no graph edge.
Available decisions come from the run’s pinned workflow.

The policy read resolves values under current server settings for the repository recorded on the run
and the specified graph revision. A nonblank instance failure override wins over the revision,
followed by the step default. A configured repository rule can switch off an optional gate.
The chain comes from the revision or the registered handler's default. The response carries policy
values and their sources only. Validation and policy reads perform no writes or provider requests.

## SignalR

`ReviewRunChanged { runId }` → invalidates `['reviewRuns']`, `['reviewRun', runId]`,
`['reviewRun', runId, 'findings']`, `['reviewQueue']`, `['reviewKpis']`.

With GitHub sign-in, the notification carries `{}`. The client refetches active review queries
through the repository-scoped API. Fleet broadcasts and terminal groups require instance-wide
access. A repository cookie can use the scoped review API and fetch a task's detail when the task
has a persistent reviewer binding to a run in that cookie's scope. Fleet task listings, queues,
session transcripts and workspace files require an instance-wide cookie. These routes use a masked
404 for a repository cookie.

Polling has no SignalR event of its own: each run a pass starts or moves publishes
`ReviewRunChanged`, and a pass that finds nothing new publishes nothing. The client refetches
`['reviewPolling']` every minute and takes the poll route's result.

## Download a reviewer context pack

Use the run detail's reviewer node execution to find its `iteration` and `itemKey` (the group
key). For example, with sign-in off, download the Markdown for group `security` in iteration 1.
With GitHub sign-in on, use an authenticated HTTP session.

```sh
api=${ANTIPHON_API:-http://localhost:17202}
run_id=00000000-0000-0000-0000-000000000001  # Replace with the run ID.
curl -fsS "$api/api/review-runs/$run_id/packs/1/security" -o review-pack.md
```

## Changelog

| Version | Change |
|---|---|
| v0 | First contract |
| v0.1 | Client-track proposals accepted:<br>- `itemKey` and `outcome` on node executions<br>- `iterations[]`<br>- gate: `allowedDecisions`, `viewerCanDecide` and reason, `decidedBy`, `passes[]` (replaces `passedBy`), `assigneeDisplayName`<br>- section `collapsed`, and a GET by revision<br>- blast radius and the actual/estimated cost split on the summary<br>- `slaWorkingMinutes`<br>- owners as `{kind, name}`, and `openedByLogin`<br>- finding `hunk`<br>- diagnostic `severity`<br>- `GET /api/review-me` |

| v0.2 | Server-track increment:<br>- iteration `baseSha` and `headSha`, and the `manual`, `push` and `recheck` triggers<br>- intake rules for `GitHub` and `Local`<br>- Refresh behaviour<br>- 403 and 503 codes<br><br>Planned, not served yet:<br>- a run-level `failureReason` (today it is in the failed node's `summary`)<br>- the all-repos `POST /api/review/refresh` (design §8.5) |

| v0.3 | The executor now walks the whole workflow to merge:<br>- a gate decision returns the run while the executor resumes it, so Approve on a walked run reads `Queued` until the next node runs<br>- Refresh is asynchronous: its 202 can return before the new `push` iteration exists, and the client follows `ReviewRunChanged`<br>- a response's `syncState` moves from `Pending` to `Synced` once the executor posts it, to `NotApplicable` on hosts without threads, or to `Failed`<br><br>Planned, not served yet:<br>- node-execution `outputs` (JSON)<br>- a finding `placement` (`Inline`, `SummaryOnly` or `BelowBar`)<br>- update-branch opt-in and recheck routes<br>- a run-level `failureReason` |

| v0.4 | Failure policy (design 3.4.1):<br>- node status `FailedContinued`<br>- node params `onFailure` (`continue` or `stop`) and `fallback`<br>- a refused commit status is a line in the step's `summary`, not a failure<br>- a failed run sets `antiphon/review` to `error`<br>- `Review:Policy:AuthorMayDecideRepos` lets a listed repo's PR author decide its own gates (`viewerCanDecide`) |

| v0.5 | Polling and manual rounds:<br>- `POST /api/review-runs/{id}/rounds` and `ReviewRoundRequest`<br>- `GET /api/review-polling`, `POST /api/review-polling/poll` and `ReviewPollingDto`<br>- the `opened` trigger for a run polling started, and `comment:<id>` for one a PR comment command started or re-rounded |

| v0.6 | Sign-in with GitHub (`Review:Auth`):<br>- `/api/review-auth/status`, `login`, `callback` and `logout`<br>- 401 `sign_in_required` on every other route while sign-in is on<br>- `viewerCanDecide` also needs repo access while sign-in is on |

| v0.7 | The "New review" text box:<br>- `POST /api/review-runs/resolve` and `ReviewIntakeResolutionDto`<br>- settings `Review:Intake` ([getting-started](getting-started.md), section 4.3) |

## Not in this slice

Trust scores, teams/org sync, checks catalogue, pack viewer UI, stats rollups, prompt layers, the learn
loop and seeding. Their screens stay as Storybook proposals until their APIs exist.

### Retained transcript timeline

- `GET /api/review-runs/{id}/executions/{executionId}/transcripts?taskId={taskId}` lists retained
  CLI streams, native one-shot files, and task ranges for the execution. The optional task ID
  filters the list to ranges owned by that task.
- `GET /api/review-runs/{id}/executions/{executionId}/transcripts/{part}?attempt={attempt}&offset={offset}`
  opens a bounded page of JSONL events, using a zero-based event offset. Pass `taskId` to require
  the same ownership check. The existing raw artifact endpoint can page large events by byte.

Both operations use the repository review scope and return no-store responses. The node panel
shows attempt, snapshot timestamp and status. `review.node.transcript_partial` Kafka notices
contain the execution, task, attempt and scoped artifact link.

## Transcript traces (GitHub #147)

Every transcript Antiphon keeps can be read as one OTLP trace in the OpenTelemetry GenAI shape, with
OpenInference content keys, so a trace viewer (the client's AgentPrism port) renders one-shot,
session, Codex and Grok transcripts the same way.

| Route | What it maps | Trace id |
|---|---|---|
| `GET /api/review-runs/{id}/executions/{executionId}/trace?format=&attempt=&part=&content=` | One execution's retained attempts: the output header, the snapshot header and the transcript artifacts (`transcript`, else `transcript-native`, plus every `transcript-range-*`), read by format | The run id |
| `GET /api/review-runs/{id}/trace?format=otlp&sessions=true&content=true` | The run trace (GitHub #112), with delegated reviewers' session rows (GitHub #127) and one-shot reviewers' retained attempts, and their text | The run id |
| `GET /api/sessions/{id}/transcript/trace?format=&content=` | One session's stored `TranscriptEntry` rows (what `GET /api/sessions/{id}/transcript` reads, without syncing from the runner first; the first 20,000 rows) | The session id |

**Full-width page (GitHub #199).** The web page `/reviews/{id}/executions/{executionId}/transcript?attempt=N`
shows one execution's trace route at full width: the result, what mattered, then every step, with the span tree under "Tree". The text is
always loaded. `attempt` (all when absent), `step` and `view=tree` stay in the URL; `content=true` in an older link changes nothing. It is a client page, not an API route: it reads `GET /api/review-runs/{id}` and the
execution trace route, so it has the run page's read scope (a run or execution outside the viewer's scope is the same
"No such review run"), and with sign-in on a pasted link returns to the page after sign-in. The node panel's Transcript tab
("Open full screen"), the Trace tab (a node, attempt or call span's "Open transcript") and each model-call record
(`transcriptUrl`, and the Trace tab's retained call) open it in a new tab; the BYOA reviews guide lists it.

**Encoding.** `format=otlp` (default) is `application/json`, an OTLP/HTTP JSON
`ExportTraceServiceRequest`: `resourceSpans[0].scopeSpans[0].spans[]`, resource `service.name`
`antiphon-review`, scope `Antiphon.Review.TraceExport`. Ids are lower-case hex (trace 32, span 16),
times are `startTimeUnixNano`/`endTimeUnixNano` decimal strings, `kind` is 1 (internal) or 3
(client), `status.code` is 0 (unset), 1 (ok) or 2 (error), and attribute values are
`stringValue`, `intValue` (a decimal string), `doubleValue`, `boolValue` or `arrayValue` of strings.
`format=jsonl` is the run trace's JSONL form (a header line, then one flat-attribute line per span).
Span ids are deterministic: the same export twice gives the same ids. Spans are in creation order
(parents before children within a transcript); build the tree from `parentSpanId`.

**Span tree.**

- Execution trace root: the execution's own span from the run trace (same span id, no parent):
  `invoke_agent {group}` for a reviewer, the node span for a Decision, Completion or Prompt execution
  (whose stored `chat` call spans are kept only when no attempt was retained).
- One attempt span per retained attempt (the latest 20), `antiphon.attempt` = N:
  `invoke_agent {cli}` (`gen_ai.operation.name: invoke_agent`, `openinference.span.kind: AGENT`,
  kind 1) when the attempt kept a transcript or the execution is a reviewer; otherwise
  `chat {model}` (`chat`, `LLM`, kind 3), an HTTP model call. It ends at the snapshot's `capturedAt`
  (else the execution's end) and starts the header's duration before.
- Session trace root: `invoke_agent {definition}` with `gen_ai.conversation.id` = `session.id` =
  the session id, `antiphon.agent.kind`, and `antiphon.in_progress: true` while the session runs.
- Under the attempt span, the session root or (run trace) the reviewer's `invoke_agent` span:
  - `chat {model}`: one per model call (a Claude `message.id`, a Codex response closed by its
    `token_count`, a Codex exec turn, a Grok response segment, a session row's `ApiCallId`). Kind 3,
    `gen_ai.operation.name: chat`, `openinference.span.kind: LLM`.
  - `execute_tool {tool}`: one per tool call, from call to result. Kind 1,
    `gen_ai.operation.name: execute_tool`, `openinference.span.kind: TOOL`.
  - `invoke_agent {agent}`: a sub-agent, nested under the `Task`/`Agent` tool span that started it
    (Claude session sidechains matched by `toolUseResult.agentId`, else by prompt, else in order; a
    stream-json sub-agent by `parent_tool_use_id`). An unmatched sidechain sits under the root with
    `antiphon.subagent.unmatched: true`. Its own `chat` and `execute_tool` spans nest under it.

**Attributes.**

| Span | Keys |
|---|---|
| Every model span | `gen_ai.provider.name` and `gen_ai.system` (the same well-known value: `anthropic`, `openai`, `x_ai`, ...), `llm.provider`, `gen_ai.request.model`, `gen_ai.response.model`, `llm.model_name` |
| `chat` | `gen_ai.response.id`, `gen_ai.response.finish_reasons` (string array), `gen_ai.usage.input_tokens`, `gen_ai.usage.output_tokens`, `gen_ai.usage.cache_read.input_tokens`, `gen_ai.usage.cache_creation.input_tokens`, `llm.token_count.prompt`/`completion`/`total`, `antiphon.usage.reasoning_tokens`, `antiphon.output.chars`, `antiphon.thinking.chars`, `antiphon.tool_calls` (string array of tool names the call asked for), `antiphon.timing` |
| `execute_tool` | `gen_ai.tool.name`, `tool.name`, `gen_ai.tool.call.id`, `antiphon.tool.arguments_bytes`, `antiphon.tool.result_chars`, `antiphon.tool.is_error`, `antiphon.tool.result: unrecorded` (no result was recorded; the span ends at the next row or the transcript's end), `antiphon.tool.diff.hunks` (Claude `structuredPatch`), `antiphon.tool.kind` (Grok), `antiphon.subagent.id`, `antiphon.subagent.duration_ms`, `antiphon.subagent.total_tokens`, `antiphon.subagent.tool_uses` (a Claude `Task`/`Agent` call) |
| Attempt | `antiphon.attempt`, `antiphon.node.execution_id`, `antiphon.provider.alias`, `antiphon.call.kind`, `antiphon.transport`, `antiphon.cli.name`, `antiphon.cli.version`, `antiphon.duration_ms`, `antiphon.duration_api_ms`, `antiphon.exit_code`, `http.response.status_code`, `antiphon.call.status` (`completed`, `failed`, `timed_out`, `cancelled`), `gen_ai.conversation.id`, `antiphon.turns`, `antiphon.result.subtype`, `antiphon.model_usage` (the Claude `result` event's `modelUsage`, compact JSON), `antiphon.usage.source` (`result` or `calls`), `antiphon.subagents`, `antiphon.compactions`, `antiphon.transcript.format` (`claude-session`, `claude-stream-json`, `codex-rollout`, `codex-exec-json`, `grok-updates`, `unknown`), `antiphon.transcript.part`, `antiphon.transcript.parts`, `antiphon.transcript.status`, `antiphon.transcript.final`, `antiphon.transcript.captured_at`, `antiphon.transcript.event_offset`, `antiphon.transcript.byte_offset`, `antiphon.transcript.truncated`, `antiphon.transcript.omitted_tool_summaries`, `antiphon.transcript.skipped_lines`, `antiphon.agent_task.id` |
| Sub-agent | `gen_ai.agent.name`, `antiphon.subagent.id`, `antiphon.subagent.tool_call_id`, `antiphon.subagent.unmatched` |
| Session spans | as the run trace's session spans (GitHub #127): `antiphon.transcript.session_id`, `antiphon.transcript.sequence_from`/`sequence_to`, `antiphon.agent_task.*` (run trace only) |

**Usage and cost, counted once.** A span whose descendants carry `gen_ai.usage.input_tokens` or
`output_tokens` drops its own token keys and keeps them as `antiphon.usage.input_tokens` and
`antiphon.usage.output_tokens`; one whose descendants carry `gen_ai.usage.cost` drops its own and
keeps `antiphon.cost_usd`. So the `chat` spans carry tokens, and the attempt (or root) carries the
cost, which no call records (a Claude `result` event's `total_cost_usd`, else the output header's
reported cost). The attempt's `antiphon.usage.*` are the transcript's own totals when it has a
`result` event (`antiphon.usage.source: result`), else the sum of its calls. The session root's
`antiphon.usage.*` are the sum of its `chat` spans.

**Run trace cost roll-up (GitHub #166).** In the run trace (`GET /api/review-runs/{id}/trace`), every
span with no cost of its own gets `antiphon.cost_usd`: the sum of its children's costs, each child's
own `gen_ai.usage.cost` or `antiphon.cost_usd`, else its own roll-up. A span with a cost of its own
(a reviewer's `invoke_agent`) is never summed below, so a nested sub-agent and the transcript turns
are not counted again; the run root equals the sum of the run's execution costs (the run header's
cost). The root also carries `antiphon.models` (string array): every model the executions and their
stored chain calls used, the costliest first, the same with `sessions` on or off. A transcript turn
(a `chat` span with tokens and no cost of its own) gets `antiphon.turn.cost_usd`,
`antiphon.turn.cost_source: price-table` and `antiphon.turn.price` (`provider:model`) when a
`Review:Providers:<provider>:Prices` row prices it (the provider is the turn's or the nearest
ancestor's `antiphon.provider.alias`, the row the turn's model's, else the reviewer's requested
model's, else `*`), else `antiphon.turn.cost_source: unpriced`; the estimate never uses the
`gen_ai.usage.cost`/`antiphon.cost_usd` keys. A model-cache hit's chain calls that cost nothing carry
`antiphon.cache.status: hit`, `antiphon.cache.key` and their share of `antiphon.cache.saved_usd`;
every hit span also gets `antiphon.cache.cached_at` and, when the viewer can read the run the answer
was made in, `antiphon.cache.origin.run_id`/`node_id`/`item`/`iteration` (GitHub #136).

**Status and error roll-up.** A failed tool call (`is_error`, a non-zero `exit_code`, a Codex or
Grok `failed` status) is `ERROR` with `error.type: tool_error`; an API error is a `chat` span `ERROR`
with `error.type` (`api_error` or the recorded class); a failed attempt is `ERROR` with
`error.type` = its status. Every ancestor of an `ERROR` span gets `antiphon.descendant_errors` (how
many are below it), and the root and every `invoke_agent` ancestor of a failed tool call get
`antiphon.tool_errors`. A parent's own status never changes because of its children.

**Events.** On the span they belong to (a `chat` span when the row is part of a call, else the
agent span): `antiphon.user_prompt` (`antiphon.prompt.chars`; with content, `antiphon.prompt.text`),
`antiphon.meta_prompt` (a Claude `isMeta` row), `antiphon.thinking` (`antiphon.thinking.chars`),
`antiphon.turn_end` (`antiphon.stop_reason`), `antiphon.compaction` (`antiphon.compaction.trigger`
`auto`/`manual`/`unknown`, `antiphon.compaction.tokens_before`, `antiphon.compaction.tokens_after`;
a Claude `compact_boundary`, a Codex `compacted`/`context_compacted`, a Grok
`auto_compact_completed`), `antiphon.compaction.summary` (a Claude `isCompactSummary` row:
`antiphon.compaction.summary_chars`; with content, `antiphon.compaction.summary_text`),
`antiphon.error` (a Codex error; with content, `antiphon.error`), `antiphon.tool.orphan_result`,
`antiphon.transcript.gap` (the capture missed part of the file), and on the root
`antiphon.trace.truncated`. Session rows add the run trace's `antiphon.queue.*`,
`antiphon.session_restart`, `antiphon.agent_session` and `antiphon.session.truncated` events.

**Timing.** `antiphon.timing: recorded` when every row carried its own time (session files,
rollouts, Grok updates); `derived` when times were spread evenly in row order: a `claude -p`
stream ends at its snapshot's `capturedAt` and starts the `result` event's `duration_ms` before
(else the attempt's start); a `codex exec --json` stream runs from the attempt's start to its
`capturedAt`. Session spans keep the run trace's rule (`derived` starts).

**Content (off by default).** Without `content=true` no prompt, answer, thinking, tool input or
result, diff, stderr or HTTP body text is exported: only counts, ids, names, models, usage, cost,
times and statuses (the session-row mapping keeps its existing 256-character redacted
`gen_ai.tool.call.arguments` preview). With `content=true`:

| Key | On |
|---|---|
| `input.value` (+ `input.mime_type`: `text/plain` or `application/json`) | `chat` (the prompt that started the call), `execute_tool` (the arguments, JSON), attempt (the retained input: brief or request), agent and session roots (the first prompt) |
| `output.value` (+ `output.mime_type`) | `chat` (the call's text), `execute_tool` (the result), attempt (the parsed answer, else the transcript's final text) |
| `antiphon.thinking.text` | `chat` (thinking folded into the call) |
| `antiphon.tool.diff` | `execute_tool` (a unified diff built from Claude's `structuredPatch`) |
| `gen_ai.tool.call.arguments` | `execute_tool` (as `input.value`) |
| `antiphon.stderr`, `antiphon.error`, `antiphon.http.body` | attempt |
| `antiphon.prompt.text`, `antiphon.compaction.summary_text` | events |

Every value is redacted whole (the repository's diagnostics redactor, paths kept; in JSON, the
`authorization`, `password`, `api_key`, `token`, `access_token` and `refresh_token` keys become
`***`) and then cut to 16,384 characters: the first two thirds and the last third, joined by the
visible marker `\n…[antiphon: N characters truncated]…\n`, with `antiphon.content.truncated: true`
on the span. A trace keeps at most 2,000,000 characters of content: past that, the spans between
the earliest and latest halves of the budget lose their content keys and get
`antiphon.content.omitted: true`, and the root gets `antiphon.content.spans_omitted`.

**Caps.** An execution or session trace keeps at most 5,000 spans: middle leaf `chat` spans go
first, then middle leaf `execute_tool` spans (every tool summary survives first); the root gets
`antiphon.trace.spans_omitted` and an `antiphon.trace.truncated` event. Session rows keep the run
trace's caps (20,000 rows, 2,000 spans and 2,000 events per session). Retained artifacts are
already capped at capture (head, tail and every tool summary; `antiphon.transcript.truncated`).

**Format coverage.** Claude session files and stream-json map prompts, calls, thinking, tools,
sub-agents, diffs and compaction. Codex rollouts and exec streams map calls (usage per response or
turn), reasoning, tool calls with outputs and exit codes, prompts, turn ends and compaction. Grok
updates map prompts, response segments, thinking, tool calls closed by their `completed`/`failed`
update, turn usage and compaction. Session rows (the session route and the run trace) carry what
the runner's normalizers keep: Codex rows have no tool calls and Grok rows record only question-tool
results.

**Scope.** Both review routes read the run through the viewer's scope before anything else (a
denied id is the same masked 404 as a missing one, with sign-in on); a BYOA key needs
`reviews.read`. The session route admits the same callers as `GET /api/sessions/{id}/transcript`
(an instance-wide cookie with sign-in on; `agents.read` for a BYOA key); a repository cookie gets
the masked 404.

## PR explainer decks (GitHub #217)

A deck turns one pull request into a short slide deck a reviewer reads before the diff: the change and its
reason with production and test +/- totals and a risk badge, up to two call-path flows with a Before/After
switch, the focus file's hunks, reviewer questions with file:line links, the rollout plan and the test plan.

**What writes what.** Code writes the `pr` block (repo, number, title, pinned SHAs, focus file, chips for size,
change kind, categories, verified findings, check runs and review states), the files list, the hunks JSON and
the test rows found in the diff (test methods and test-case rows are `in-pr`; a layer the PR body alone claims
is `documented`; a layer with no evidence is `missing`). Questions start from the run's open findings through
the deck's round. Automatic generation uses the verified survivors from Publish's resolved inputs,
including their primary and folded checks, even before the executor saves the findings. An earlier
deck can use pending evidence from a single collator and verifier. With competing producers, it
leaves the checks open until Publish binds the candidates.
A partial result can supply a scored survivor or a deterministic check. Disproved candidates and unverified
pass-throughs do not count. Publish records `verifiedByFinding` in its output, keyed by finding
key. Only an explicit true value qualifies a stored finding. Carried findings keep their last
recorded verdict. A legacy finding without one leaves its check unanswered. Next come high-risk
(major or blocker) checks that no finding answers.
Publish records the extra check IDs of each new finding in its result. The deck uses only the current
iteration's successful Publish result for these IDs. A carried finding or an older result without that
evidence leaves secondary questions open. A check selected
in any iteration through the deck's iteration counts once, using its latest selected description. The deck
uses the last available categorisation through that iteration, even across workflow node renames.
The model writes the summary, the flows, the questions'
wording and the rollout plan, in the shape of
`$defs/answer` of `GET /api/review-decks/schema`; the engine then checks its identifiers (a flow node's
`symbol` must occur in the diff) and every hunk id and file:line against the diff at the head SHA (a line
outside the diff must be inside the file at the head), drops what does not resolve and records why. Prose
carries a label: `verified`, `documented`, `inferred` or `missing`; a model claim of `verified` with no checked
reference is stored as `inferred`.

**Diff input (GitHub #311).** A single-PR deck ranks `deck.diff` by the reviewer pack's file classes, production
first. The policy setting `deck.diffChars` (`Review:Policy:Deck:DiffChars`, default 24000, minimum 500) budgets
whole file sections for reviewer and release decks. The outline, each first write or regeneration of a slide,
and the summary card use one third of that value, rounded down. On overflow the deck summarises tests and
the pack's summary classes (generated files and snapshots by default) as counts with file names, unless
those are the only classes present. Other files that do not fit keep their line counts and hunk headers.
These counts, paths and headers sit outside the character budget. The stored hunks keep their original order
and IDs, including hunks the model did not see.

`story.diffCoverage` records the whole-deck or outline input. For a separately written slide, use
`story.slides[i].diffCoverage` when present. Each entry gives a `path` and its `state`.

The deck shows it on each slide (GitHub #311 follow-up): a slide written from part of the diff carries a
**Partial diff: 3 of 15 files in full** badge; on hover it lists the files the model saw in full, in part (`headers`,
`summarised`) and not at all (`noText`). A slide whose call saw every file in full shows nothing.

| State | What the model received in `deck.diff` |
|---|---|
| `full` | The complete file section supplied by the host |
| `headers` | Counts and hunk headers only |
| `summarised` | The path and a count for its class |
| `noText` | No patch for this changed file |

Older stories and split updates that omit `deck.diff` have no deck-wide coverage list. For a carried slide,
consult the previous deck named in the update. The separate `deck.budgetChars` setting controls the size of
incremental calls.

**Focus file.** The request's anchor (a path, or the code host's `diff-<sha256 of path>` anchor), else the file
with the highest risk score: categorise's highest blast-radius score on a production file, plus a weight per
verified finding in it by severity, with its size as a tie-break.

**The node, and the default.** The `ExplainerDeck` step is a completion node that sits after `verify`. It is
**not** in the default `pr-review` graph, because it makes a model call on every run; a graph without it makes
no deck model calls. A repo or instance workflow adds it, for example:

```yaml
nodes:
  deck: { kind: completion, run: ExplainerDeck, onFailure: continue, description: "Writes the PR explainer deck." }
edges:
  - verify -> deck -> publish
```

Any run can also get a deck on demand from its run page (`POST /api/review-runs/{id}/decks`), whether or not
its graph has the node.

**Storage and links.** Each deck is a run artifact in `ReviewDecks`, keyed by repo, PR and head SHA and owned by
the run that made it (deleted with the run). The run page's Deck tab shows it inline and lists every deck of
the PR the viewer can read. **Open standalone** opens `/reviews/{runId}/decks/{deckId}` full screen; `#/3`
opens slide 3. **Download** returns one self-contained HTML file that opens offline. All of them apply the
run's read scope: a viewer who cannot read the run gets 403.

**Rendering (GitHub #221).** The Deck tab and the standalone page render the stored story and hunks JSON with
the client's own stack: Mantine blocks (change summary with totals and a risk badge, file list, question cards,
test matrix, rollout plan), `@xyflow/react` flows with nodes coloured by state and a Before/After toggle, and
highlight.js diff hunks with the changed lines marked. Keys in both views: arrows, PgUp/PgDn, Space, Home/End,
1 to 9, `?` for help, B for Before/After and Esc to close the drawer; the URL keeps the slide (`#/N`). Clicking a
flow node, or Enter on it, opens a side drawer with its hunks. A file:line inside the diff links to the PR's
Files tab at `diff-<sha256 of path>R<line>`; any other line links to the file at the head SHA.

**Lazy generation, cache, regenerate and cost (GitHub #218).** The deck is generated as a whole, lazily: a review
run writes no deck content at the end of its workflow, and the first open of the Deck tab, the standalone link
(`/reviews/{runId}/decks/current`) or the download starts one generation call (`POST /api/review-runs/{id}/decks/open`)
that returns every slide. The tab shows a placeholder until the deck arrives (the completion adapters do not
stream, so the slides arrive together). The deck is cached under repo, PR, head SHA, deck kind and deck prompt
version. The per-PR prompt hash covers the instructions, context format, diff selection algorithm and effective `deck.diffChars`.
The story's `findingEvidence` hash binds the eligible findings and the successful Publish execution
ID when present. A deck covering multiple pull requests binds each member's evidence. A cache hit
requires matching evidence as well as the head and prompt version. Automatic generation and the
PR comment's summary preview check the publication in progress. A recheck that publishes again
invalidates the earlier deck even at the same head. Older and unstamped decks stay readable by ID.
When the server cannot confirm the stored evidence, detail, slide history and HTML show a warning
and suppress verification badges, counts and risk claims. The stored story stays intact.
**Regenerate slide** (`POST .../decks/{deckId}/slides/{n}/regenerate`) reruns one model-written slide (the change,
a call path, the questions or the rollout; the read-first and test-plan slides are written by code) with one call
that sends the deck so far as context and asks for that slide's fields only, checked against the diff like a whole
deck; the other slides are unchanged and every version of the slide is kept, so the viewer can switch between them.
Each deck shows its model, tokens and USD, each regenerated version its own, and the total is the deck's call plus
its regenerations.

The setting `deck.generation` (`Review:Policy:Deck:Generation`, `deck: { generation: lazy }` in a policy layer or
`.antiphon/review/policy.yaml`) chooses:

| Value | Behaviour |
|-------|-----------|
| `lazy` (default) | No deck call until someone opens the deck; then one call. |
| `auto` | The workflow writes the deck at publish or at its `ExplainerDeck` node. If required decisions are missing, it skips generation without failing publish. |
| `never` | No deck call; the Deck tab, the standalone link, generation, slide regeneration and the download are refused (409 `review_deck_disabled`). |

It resolves like any other policy value (default, instance, org, team, graph, repo file, run), the most specific
layer winning; guards pin it (`locked`), and `raiseOnly`/`lowerOnly` compare `never < lazy < auto`.
`deck.kinds.<kind>` sets one deck kind over `deck.generation` (`reviewer` is the only kind until GitHub #219). The
policy preview lists `deck.generation` with the layer that set it (`default` when none did). A viewer's own
preference (`PUT /api/review-preferences { deckGeneration }`) sits on top and only lowers it: `never` hides decks for
that viewer and `lazy` allows on-demand generation where the policy does; `auto` is refused, and a preference never
raises a layer's `never`. A graph's `ExplainerDeck` node keeps its #217 behaviour while no layer sets
`deck.generation`; once a layer sets `lazy` or `never`, the node records "No deck written" and makes no call.

**Incremental updates (GitHub #218 follow-up).** Lazy open, auto, the node and Generate deck can update
the newest readable, completed deck of the same kind at an earlier head SHA. Its evidence must match
the new generation's inputs. Missing or different evidence starts a fresh deck without sending the
old story. Even for a compatible source, an unchanged summary gets its risk from the current code.
Only a new model answer can raise it. The update call receives the following inputs.

- the latest pack: the same `deck.*` inputs as a first deck call at the new head (PR, body, files, categorise,
  checks, seeded questions, tests, diff);
- `deck.interdiff`: the change from the previous deck's head to the new head, the range diff the later review
  rounds use (`since..head`), after the code host's commit list confirms the old head is still on the new
  head's first-parent chain (the fix-check ancestry test, GitHub #65/#66/#115). After a force push or rebase
  (not an ancestor, or not reachable) the whole diff base..head is sent instead and the input and the deck's
  `update.interdiffNote` say so;
- `deck.previous`: the previous deck (story with each slide's current version), each slide with an id
  (`change`, `flow1`, `flow2`, `read-first`, `questions`, `rollout`, `tests`) and whether the interdiff touches it.

The instructions say to modify, not recreate: keep slides whose code did not change, update only the affected
slides, flows and questions, add a flow only when the change needs one, remove a slide only when what it shows
is gone, and answer `changes: [{ id, change }]` (`unchanged`, `updated: <why>`, `added`, `removed`) plus only the
fields of the updated or added slides. The engine starts from the previous deck's model half (flows' hunk ids
mapped to the new hunks when their lines are the same), applies the changes, and assembles the deck with the
same code as a first deck, so the PR block, the files, the hunks and the test rows are recomputed and every
reference is checked against the new diff. A slide that comes out byte-for-byte as before is carried over
without model output: its previous JSON and version history (provenance and cost) are kept and it is marked
`carried from <old sha>`. Every slide gets a change note: `unchanged`, `updated` (the model's why, or
"recomputed by code" when only code-written parts moved), `added`, or `removed`. The Deck tab and the standalone
page show a badge per slide (unchanged / updated / new) and a **Changes since <old sha>** panel with the notes,
the interdiff used, the split and each call's cost, and a link to the previous deck, which stays readable.

**Size.** `deck.budgetChars` (default 80000 characters, minimum 500) bounds one update call's input. Under it,
one call gets everything. Over it, the previous deck is sent as one named input per slide
(`deck.previous/<id>`) and the interdiff as one per file (`deck.interdiff/<path>`), with the whole diff left out
of the pack. Still over, the update is split into one call per touched slide that refers to files (a flow, the
questions), one call for files new since the previous deck (which may add a flow), each with only its slide and
its files' interdiff (capped), and then a small merge call that writes the deck-wide slides (the change summary
and the rollout) from the groups' results; slides the interdiff does not touch are in no call. Each call's
model, tokens, cost and input size are recorded in the deck's `update.calls`, and the deck's tokens and cost
are their sum. A deck whose story and hunks JSON exceed 256 KiB is stored in `ReviewDeckParts` (the story
header, one part per slide, the hunks header and one part per file's hunks) instead of one blob per column;
listings never read either, and the deck routes, the standalone page and the download assemble it whole.

**Settings.** `deck.incremental` (`Review:Policy:Deck:Incremental`, `deck: { incremental: false }` in a policy
layer) is on by default; `false` writes every deck from scratch. **Rebuild from scratch** on the Deck tab
(`POST /api/review-runs/{id}/decks { rebuild: true }`) writes one deck from scratch on request, ignoring the
previous deck (`updateMode: rebuild`).

**Outline first, each slide on open (GitHub #218, reopened).** With `deck.perSlide` (`Review:Policy:Deck:PerSlide`, on by
default) the lazy first open of a reviewer or release deck makes one small outline call (the headline, up to two
flow titles, whether more questions are needed) instead of the whole deck. The stored deck has code's slides
written in full (read first, test plan, post-release tests) and every model slide as a placeholder, listed 0-based
in the story's `pending`. Opening a pending slide (`POST .../decks/{deckId}/slides/{n}/open`, which the Deck tab
and the standalone page call when the slide is shown) writes that slide only, with one call that sends the deck
so far; it is stored for every later viewer, and its cost and tokens are added to the deck's. Two viewers opening
the same slide make one call. `deck.prefetchNext` (off by default) also writes the next pending slide. A summary
card, a deck over several PRs, a generate, a rebuild and an update of a previous deck stay whole-deck calls; a
deck with slides still pending is not used as the previous deck of an update.

**Layer instructions for PR decks (GitHub #313).** The outline, the first write of a pending slide and
**Regenerate slide** use the resolved `prompts/pr-deck/slide-<kind>.md` alongside the layer style. Each call
keeps its own answer shape and names the file and layer before the guidance. A plain file supplies the same
guidance to all three calls. With no slide file, each call keeps its built-in instructions and any style override.

To override the shared guidance for one call, use `<!-- @section: outline -->` for the outline or
`<!-- @section: slide-summary -->` for both writing and regenerating the summary. The other slide sections are
`slide-flows`, `slide-questions`, `slide-rollout`, `slide-config`, `slide-rollback`, `slide-watch` and `slide-story`.
All remaining text, including sections with other names such as `slide-guidance`, is shared by calls without
an override. Whole-deck generation uses the entire file. Moving text between calls changes the prompt version
even when the whole-deck text stays the same.

**A layer sets the slides and their order (GitHub #314).** In an org bundle, put this example in
`policy.yaml` to give the approver a story deck at the gate.

```yaml
policy:
  deck:
    outlines:
      reviewer:
        - { slide: story, words: 120 }
        - { slide: images }
        - { slide: read-first, words: 120 }
        - { slide: flows }
        - { slide: rollout, words: 120 }
```

The picker previews **Before and after → Screenshots → Read first → Call path → Rollout** even before
generation. With a focus file, paired screenshots and two flows, the deck has those five slides. With
one flow, it has four. In `prompts/pr-deck/slide-reviewer.md`, ask for the first graph to connect the old
state through the changed rule to the new state, then a second graph tracing one real call path.

Set `deck.outlines` per kind in a layer, a repo entry or `Review:Policy:Deck:Outlines`. A list replaces
the previous list. An absent or empty effective list keeps the built-in deck. Omit `read-first` to skip the
focus file, or use `{ slide: change, files: false, words: 120 }` for a summary without files. Omitting
`questions` also suppresses question seeds. The engine skips entries with no images, focus file,
questions or available call paths. If every entry in a nonempty outline is skipped, the deck opens on
one **No content** slide marked `missing` and reports the reason in `problems`.

| Slide | What it shows |
|---|---|
| `change` | The change includes the summary and the file list unless `files: false` |
| `story` | Before and after pairs the summary with the first model flow (reviewer only) |
| `flows` | One Call path slide per flow, excluding the first flow whenever Story is present |
| `read-first` | Read first shows the focus file and its hunks |
| `questions` | Seeded questions and questions from the model |
| `rollout` | The rollout plan and contracts |
| `tests` | Test plan rows written by code |
| `config`, `rollback`, `watch`, `post-release` | Configuration, rollback, monitoring and post-release tests (release only) |
| `images` | Screenshots from the PR body (GitHub #315) |

Story shows the whole graph at once in the viewer and in new downloads, including added and removed
nodes and edges. The Before/After switch and B shortcut apply to ordinary paths. Their setting survives a
visit to Story. Story can appear anywhere in the list. If the model supplies no flow, Story keeps the
summary and reports the omission. In an outline-first deck, opening Story writes the summary and flow
in one call. Regenerate rewrites both.

`words` (20–1000) sets a per-slide limit on whitespace-separated words. It covers the headline, why,
summary points, risk reason, question bodies and asks, plan steps, and card titles and bodies.
Graph labels, screenshots, hunks, file lists, test rows and navigation are outside the count. The
model receives the limit. The builder drops trailing items first, then shortens remaining prose at
word boundaries with an attached ellipsis (…). It gives priority to the risk reason and question body.
Assembly reports the original and final counts in `problems`.

Changing the outline changes the prompt version and marks stored decks of that kind stale. The validator
accepts outlines for `reviewer` and `release` only, requires unique supported slides and in-range word limits,
and accepts `files` only on `change`.

**Screenshots from the PR body (GitHub #315).** Code reads the PR body's images (Markdown `![alt](src)` and
`<img src alt>`) and keeps only files of the PR's own repository: a relative path (read at the head), or a
`blob`/`raw` link of the same repository on the code host (`raw.githubusercontent.com` too when the code host is
github.com), read at the commit the link names, else at the head, trying each split of a branch name that holds
slashes. Any other address (another host, another repository, `http`, `data:`) is dropped and counted in the
deck's `problems`; at most 8 images. Each becomes an `image` block `{ id, src, alt, caption, pair }`: the pair is
`before` or `after` from its table column header (Markdown or HTML table), its alt text or the line above it
(`**Before**`); the caption is the alt text, else the column header, else the file name. A reviewer deck shows them
on a Screenshots slide right after The change, before and after side by side when the body pairs them; an outline
places it with `images`. The model never writes an image address. The Deck tab and the standalone page load each
image from `GET .../decks/{deckId}/images/{id}`, which reads the file through the code host with the run's
credentials (so a private or self-hosted repository works) and serves only PNG, JPEG, GIF and WebP of at most 5 MB
(SVG is refused); the download inlines them as `data:` URIs (at most 15 MB in all), and an image it could not read
shows its caption and address. Images uploaded to GitHub's attachment store (`user-attachments`) are not files of
the repository, so they are not shown.

**What code writes on the slides (GitHub #318).** The PR block's chips name the change kind once (a category equal to it is
left out, and categories differ by more than case) and the review state of each reviewer except the engine's own account
(the code host's posting login). A test-plan row is one test method; a parameterised method counts its cases in the
row's detail (`test method, 3 cases`), and cases added to a method the diff does not show are one row (`2 new cases`). A
file whose added lines use a browser driver (`@playwright/test`, Cypress, `page.goto(`) or that sits in a
`playwright`, `cypress`, `e2e` or `browser-tests` folder is a browser end-to-end test, in the integration layer; a JSX
test file or one rendering through Testing Library is a component test (unit layer, named in the detail). On Read first a
hunk of 30 lines or more at the top of a file (a new file) opens at the declaration the change is about (the one holding
the file's most severe kept finding, else the first method-like declaration, with its doc comment and attributes), with
the lines above folded behind "Show N lines above": a `hunk` block's `from` is that first line. The built-in prompt asks
for flow node labels of at most five words, and a summary point stays `verified` only when it names its identifiers in
backticks and each is in the diff (else it is stored `inferred`). A flow node's second line leaves out a symbol its label
already names and a `verified` provenance; its tooltip has the full label, state, symbol and provenance.

**What a reviewer deck asks, and the findings chip (GitHub #316).** `deck.questions` (`Review:Policy:Deck:Questions`, any
layer) chooses what a reviewer deck seeds as questions: `findings` (the verified findings only), `checks` (only the
selected checks of major severity or above that no finding answers), `both` (unset reads as both, as before) or `none`
(no Questions slide: no seeds, and the model's own questions are left out too). A reviewer outline (`deck.outlines`)
without a `questions` slide seeds none. `deck.findingsChip: false` (`Review:Policy:Deck:FindingsChip`) leaves the
verified-findings chip out of the PR block, for teams that look at findings separately (see the finding deck below). A
check question no finding answers is labelled `check` (blue), not `missing`: it is a question for the author, not a
defect of the PR. Each setting other than the default adds a note to the instructions and changes the prompt version,
so stored decks go stale. The validator refuses any other `deck.questions` spelling.

**A deck for one finding (GitHub #317).** Kind `finding` explains one finding of a run. It opens from the finding:
"Explain in a deck" beside the finding on the run's Findings tab, and an "Explain it in a deck" link after "View this
finding in Antiphon" in the finding's inline comment (with a public base URL, and left out while finding decks are off).
Both go to `/reviews/{runId}/decks/current?kind=finding&finding=F3`, which calls
`POST .../decks/open?kind=finding&finding=F3`. Its slides: The finding (the model's headline, why and risk beside code's
claim card: key, severity, check, file:line, the finding's body and its suggested fix), Call path (up to two flows the
model writes: the path to the line as the code runs now, and with the suggested fix, where the steps the fix adds are
`added` and the ones it removes `removed`), Evidence (the hunk at the finding's line, then up to three changed hunks
that call the method or function the line is in, with a `missing` card when the line is not a changed line at this head
or no changed hunk calls it), What verify checked (the verifier's facts and worth scores with its reasons, from the
publication by finding key, or the current verification before publication, falling back to stored scores)
and Questions. The model gets the finding as the `deck.finding` input. Only a currently eligible finding seeds a
verified question and contributes to code risk. The deck is written whole in one call
(no outline, no incremental update, no slide-by-slide regeneration: 409 `review_deck_slide_code_written`). Its cache key
is the run, the head SHA, the prompt version and the finding's key and lines (`F3@src/Lease.cs:40-44`, stored in the
deck's `Finding` column). Reuse also requires current evidence. A new push marks the deck
stale and a finding whose lines moved gets a new deck on its next open. Only the run's own finding decks are reused (a
key is per run). Generation is `deck.kinds.finding` over `deck.generation` (lazy by default; `never` hides the comment
link and refuses the open with 409 `review_deck_disabled`). The run's deck list shows finding decks with their kind; the
kind row has scope `finding`.

**Context for per-PR slides.** The outline, first write and regeneration calls include the PR description (`deck.body`, at most 6,000
characters), selected review checks (`deck.checks`), host check conclusions or current statuses
(`deck.check-runs`) and test rows (`deck.tests`). These inputs share 12,000 characters with the current
story (`deck.story`) when writing a slide. Shorter inputs leave more room for longer ones. The story
omits deck and slide coverage before budgeting. The ranked diff keeps its separate one-third allowance.

Slide requests refresh the question seeds, status chips and code risk from current review evidence.
Writing or regenerating Questions respects the chip setting and refreshes code risk even on written summaries. If the last
finding closes and the model supplies no further questions, the slide displays **No open questions**.
Its position and earlier versions remain available.

**Chain and timeout.** `deck.chain` names the completion chain deck calls run on when the workflow has no deck
node (default: `completions-cheap`, the chain verify uses), so decks can use a slower model than verify.
`deck.timeoutSeconds` (minimum 5) replaces each provider's own timeout for deck calls only.

### Deck kinds and decks over several pull requests (GitHub #219)

**Kinds per pull request.** Each kind has its own outline, prompt and prompt version, so its own cache key and its
own stored deck and URL: the **reviewer deck** (GitHub #217: the change, call paths, read first, questions,
rollout, test plan), the **release deck** for on-call and the release manager (the change, the rollout order,
the configuration and deployment changes, where code lists the config and deployment files and the model says
what they change, the rollback plan, what to watch after release, and the post-release test rows code found,
`missing` when there are none) and the **summary card** (one slide: headline, why, up to three points and the
risk). The Deck tab has a kind picker; each kind opens lazily (`POST .../decks/open?kind=release`, standalone
`/reviews/{id}/decks/current?kind=summary`), is cached by repo, PR, head SHA, kind and that kind's prompt
version, goes stale on a push, and can update its own previous deck when the evidence matches (the
update call names the kind and its slide ids in `deck.kind`). The `ExplainerDeck` node takes a `kind` param
(reviewer by default). Generation resolves `deck.kinds.<kind>` over `deck.generation`; a general `auto`
writes only the reviewer deck at publish (another kind is written at publish only by its own
`deck.kinds.<kind>: auto`), and `never` turns every kind off. An unknown kind name under `Deck:Kinds` stops
startup.

**Summary card in the PR comment.** `deck.commentCard: true` (`Review:Policy:Deck:CommentCard`; off by default,
so the comment is unchanged) adds `[Summary card](<.../reviews/{run}/decks/current?kind=summary>): <preview>`
after the run link when `Review:PublicBaseUrl` is set and the summary card is not `never`. The preview is the
stored card's headline and risk at this head, else code's own risk line; posting makes no model call, the link
opens the card lazily.

**Decks over several pull requests.** `POST /api/review-runs/{id}/decks/multi` makes a **linked change** (this
run's PR, the PRs named as `owner/name#12`, a pull request URL or `#12`, and with discovery the PRs its body
cross-links and the readable review runs whose title or branch has its ticket key) or a **release deck over a
ref range** (every PR merged between two refs of the run's repo, read from the code host's commit list: merge
commits and squash merges). Each PR with a readable review run is read from its newest run at its head now:
its hunks (ids carry the PR's place, `p2-h3`), test rows, seeded questions, categorise and findings. The linked
deck shows the PRs with their pinned head SHAs, risk badge, test status and step in the rollout, one flow
across the repos, questions and the test plan; every file:line reference carries its repo and is checked in
that repo's diff (and the file at its head), so its deep link goes to that repo at that head. The release
deck lists every merged PR grouped by area (the top-level folder of its production files; `unknown` with no
review run, risk `unknown`), with an area note, the rollout order, the rollback plan and what to watch. Each
deck pins every PR's head SHA in `ReviewDeckMembers`; a later head of any of them (a push) marks the deck
stale and the listing names which PR moved and to what. A linked deck also requires an unambiguous newest
readable run for each PR, including its owner. A newer run at the same head invalidates the old pin.
Linked decks do not follow repository renames. Review and reference each PR by its current repository name.
Generation from a superseded owner returns 409 `review_deck_stale_owner`. Open from the current run.
Matching runs, heads, evidence and prompt version permit a cache hit. After a push, compatible evidence
allows the model to update the previous deck. The deck lists on the run page of every member
PR. Decks over several pull requests are only made on request (no `auto`); `deck.kinds.linked` or
`deck.kinds.release-range: never` turns them off. A slide of such a deck is not regenerated alone.

## On-disk store for cached remote data (GitHub #323)

The server keeps a small store of its own on disk for data it would otherwise fetch from the code host again: one
interface (`ILocalStore`) for every feature, with keys in namespaces. Entries survive a restart; memory caches did not,
so every deploy used to read everything again.

**Where it lives.** `Store:Root` (absolute). When it is empty the store sits beside an explicitly set
`DataProtection:KeyRingPath`: every compose stack sets that to `/state/keyring` on its persistent `/state` volume, so the
store is `/state/store` there. With neither set it is `%LOCALAPPDATA%\Antiphon\store` on Windows and
`<data root>/antiphon/store` elsewhere. The root is read once, at startup. At startup the server logs the resolved root
and checks that it can be written (it makes the directory and writes and deletes a probe file): `Store root: <path>
(writable).`, or a warning naming the reason and `Store:Root` when it cannot be, for example a read-only root file system or
HOME with no key-ring path set (GitHub #323 follow-up). An unwritable store still serves every read as a miss.

**Format.** One file per entry, `<root>/<namespace>/<hash[0..2]>/<hash>` (the hash is the key's SHA-256): a small binary
header (magic `ALS1`, created, last read, expires, the fetch time, the key, a version such as a commit SHA or an ETag,
the payload's SHA-256 and length), then the payload, Brotli-compressed when that is smaller. Writes go to `<root>/_tmp`
and are renamed into place, so a reader sees a whole entry. The index is in memory, rebuilt from the headers at startup.
A damaged file is deleted and read as a miss. Concurrent misses of one key make one fetch; a failed fetch is never kept.

**Expiry and archive.** An entry expires after its writer's time to live, else its namespace's `Ttl`, else never. A
sweeper runs at startup and every `Store:SweepInterval` (default 1 hour; `Store:SweepEnabled: false` stops it):

- an entry nobody read for `UnreadDeleteAfter` (default 7 days) is deleted;
- an expired entry moves to `<root>/_archive/<namespace>/<yyyy-mm-dd>/`, which is deleted after `ArchiveRetention`
  (default 30 days; 0 deletes the entry at once);
- each namespace, then the whole store (`Store:MaxBytes`, default 1 GiB), is kept within its byte cap by evicting the
  least recently read entries.

| Setting | Default | |
|---|---|---|
| `Store:Root` | beside the key ring, else the per-user data root | restart to change |
| `Store:MaxBytes` | 1073741824 | live |
| `Store:SweepInterval` | `01:00:00` (at least a minute) | live |
| `Store:SweepEnabled` | `true` | live |
| `Store:Namespaces:<ns>:Ttl` | none (`codeowners`, `pr-state`: 7 days) | live |
| `Store:Namespaces:<ns>:UnreadDeleteAfter` | 7 days | live |
| `Store:Namespaces:<ns>:ArchiveRetention` | 30 days (`pr-state`: 7 days, `code-host`: none) | live |
| `Store:Namespaces:<ns>:MaxBytes` | none, the store's cap only (`code-host`: 256 MiB) | live |

A namespace is lower-case letters, digits and `-`. Every key but the root is read on each use, so a database
override (`PUT /api/settings/overrides`) applies at once.

**Stats and deletes.** `GET /api/store/stats` returns the root, bytes, cap, last sweep and, per namespace, entries,
bytes, hits, misses, hit rate, evictions, archived and unread-deleted counts, and the fetch time its hits saved (the
fetch time stored with each entry, summed over hits since the process started). `DELETE /api/store/{ns}` (operators
only) deletes one key (`?key=`), every key under a prefix (`?prefix=`), or the whole namespace, and returns
`{ namespace, deleted }`. `/metrics` carries `antiphon_store_hits`, `_misses`, `_evictions`, `_archived`,
`_unread_deleted`, `_fetch_saved` (ms) and `antiphon_store_bytes`, each by `namespace`.

**First user: CODEOWNERS (namespace `codeowners`, 7 days).**

- *At a commit* (owner resolution at intake, the trigger's file owners): the key is the repository (its canonical
  identity, else `host:owner/name`) and the full commit SHA. What the commit holds is kept, the file or that it has none,
  so a repository with no CODEOWNERS is not asked again for that commit. A file at a commit never changes, so the
  7 days are only for space. After a restart, owners for a commit already seen are resolved with no CODEOWNERS fetch.
  A read that fails counts as no file, as before, and is not kept.
- *The default branch's copy* (the layer team, GitHub #271): the key is the repository and `#default-branch`. It keeps
  the winning location and its text (or that there is none) for the namespace's 7 days, with the file's ETag as the
  entry's version. The answer is used for a day from when it was read, across restarts and in memory alike, with no
  fetch. Then one check per repository (CARD-2575) reads `contents/{path}` with no ref, which follows the current
  default branch, probing `.github/CODEOWNERS`, `CODEOWNERS` and `docs/CODEOWNERS` in order and sending the stored
  ETag only to the location that issued it. A 304 keeps the copy and starts a new day; a 200 replaces the text and the
  ETag. Only a 404 moves on to the next location. A failed check keeps the copy only as the next check's validator,
  leaves the layer team unknown and checks again a day later; a failed first read keeps nothing. A team set on the
  repository always wins. A host without this read falls back to the file at the branch tip.
- *A push to the default branch* drops the default branch's copy when a listed commit adds, modifies or removes a
  CODEOWNERS path. When the payload may omit commits (its `size` exceeds the list, there is no count and the list is at
  GitHub's 2,048-commit limit, or the list is missing), one `before...after` compare decides: only a complete
  comparison from `before` with no CODEOWNERS path on either side of a change keeps the copy; a failed, capped or
  divergent comparison drops it. The decision is made before the route filter, so an unrouted repository's copy goes
  too, and it waits for a read in flight so that read cannot write the old owners back. Copies at a commit are kept.

**Code-host answers (namespace `code-host`, GitHub #324).** Each GitHub GET answer that carries an ETag, keyed by host,
media type and URL, with the ETag as its version (`Review:CodeHostCalls:PersistResponses`). After a restart the next read
sends `If-None-Match` and a `304` costs no rate limit and no body. Least recently read answers go first past 256 MiB, and
nothing is archived. Remembered facts share the namespace under `memo|`: a repository whose branch protection answered
403 or 404, or a branch with no protection, for `ProtectionUnreadableHours`.

**Pull request state (namespace `pr-state`, GitHub #324).** One entry per tracked pull request, keyed by the repository's
canonical identity and the number: state, head and base (ref and SHA), title, a hash of the body, draft, mergeable,
labels, requested reviewers and teams, the latest review per reviewer, the comment and thread cursors and the checks at
the head. Events keep it current with no call: `pull_request` (the whole object), `pull_request_review`, review comments
and threads, `issue_comment`, `status`, `check_run` and `push` (the head of open pull requests on the pushed branch). Every
pull request read writes it too. An unchanged entry is written at most hourly. The daily reconcile compares a fresh read
with it, and keeps its last report under `reconcile-report`.

Not built yet: one GraphQL query for everything a refresh reads of a pull request (GitHub #324 kept the REST reads, each
answered once and revalidated by ETag).
