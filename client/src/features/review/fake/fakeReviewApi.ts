import { ApiError } from '../../../api/client'
import { oneShotReviewerSpans, otlpDocument } from '../../trace-viewer/traceFixtures'
import { WORKFLOW_REVISION_NAME_MAX, WORKFLOW_REVISION_NOTE_MAX } from '../../../api/reviewEngine'
import type {
  CloseReviewRunRequest,
  CreateReviewRunRequest,
  DryRunPublishItemDto,
  ExecutionArtifactDto,
  ExecutionArtifactPart,
  ExecutionArtifactsDto,
  ExecutionTextPageDto,
  FindingAction,
  FindingEventDto,
  FindingResponseRequest,
  ReplyIntentCorrectionRequest,
  FindingStatus,
  GateDecisionRequest,
  GateKind,
  ListResult,
  ModelUsageDto,
  NodeExecutionDto,
  QueueItemDto,
  QueueScope,
  ReviewApi,
  ReviewFindingDto,
  ReviewGateDto,
  ReviewNudgeResultDto,
  ReviewIntakeResolutionDto,
  ReviewKpisDto,
  ReviewOpenGateDto,
  ReviewPollingDto,
  ReviewRoundRequest,
  ReviewRunDetailDto,
  ReviewRunEvalDto,
  ReviewRunFilter,
  ReviewRunListResult,
  ReviewIterationTrigger,
  ReviewRunSummaryDto,
  ReviewIgnoreDto,
  ReviewStage,
  ReviewViewerDto,
  RunFindingResponse,
  SlaState,
  WorkflowGraphDto,
  WorkflowPolicyDto,
  WorkflowRevisionSummaryDto,
  WorkflowValidationDto,
} from '../../../api/reviewEngine'
import { prRef } from '../reviewFormat'
import { RUN_STATUS_META } from '../reviewMeta'
import { DEFAULT_FAILED_ACTIVE_DAYS, isFinishedRun } from '../runs/runFilters'
import { fakeIntakeUsedModel, resolveFakeIntake } from './fakeIntake'
import {
  BOT_LOGIN,
  FAKE_MODELS,
  FAKE_PEOPLE,
  FAKE_TEAM_SLA_MINUTES,
  ID_KIND,
  createSeed,
  makeExec,
  personName,
  seedGuid,
  type ExecFactory,
  type ModelKey,
  type RunMeta,
} from './seed'
import { ABOUT, LAST_OPENED } from './runExtras'
import { DEFAULT_WORKFLOW } from './workflowSeed'
import { FAKE_STEP_CATALOGUE, fakeWorkflowNodePolicy, validateWorkflowGraph } from './validateWorkflow'

/**
 * The in-memory review API. It implements the contract's `ReviewApi` against seeded data and keeps
 * state: responses change finding status and add events that go Pending → Synced; gate decisions
 * move the run (AnotherRound → round + 1 with the steer stored, Approve → awaiting merge, Close →
 * closed); assign and pass change the queue; the sync retry routes retry failed syncs; Refresh rechecks a failed
 * run (a `recheck` iteration on the same head); KPIs are recomputed on every read. Viewer fields
 * (`GET /api/review-me`, each gate's `viewerCanDecide` and its reason) are computed against
 * `actor()` on every read, and decisions are refused with the same reason. Errors are `ApiError`s
 * shaped like the server's Problem Details (404 / 409 / 422).
 * `resolveIntake` reads the "New review" text with the pure resolver in ./fakeIntake.ts.
 *
 * `subscribe` is the fake's stand-in for SignalR `ReviewRunChanged { runId }`: it fires on every
 * change, including the delayed sync flips, so the UI invalidates exactly as it will in HTTP mode.
 */

export interface FakeReviewApiOptions {
  now?: () => number
  /** Artificial latency per call. 0 resolves on the next microtask. */
  latencyMs?: number
  /** Latency of a text intake check that used a model. Defaults to six times `latencyMs`. */
  aiLatencyMs?: number
  /** Delay before a Pending event becomes Synced. */
  syncDelayMs?: number
  /** Delay between steps when a new round runs. */
  progressStepMs?: number
  /** The acting user (identity comes from auth in the real API). */
  actor?: () => string
  random?: () => number
}

export interface ReviewRunChangedEvent {
  runId: string
}

export interface FakeReviewApi extends ReviewApi {
  subscribe(listener: (event: ReviewRunChangedEvent) => void): () => void
  /** Re-seeds from scratch and cancels pending timers. */
  reset(): void
  /** Drops every run and cancels pending timers: the empty state a fresh server shows (stories). */
  clear(): void
  /** Cancels pending timers (tests). */
  dispose(): void
}

const OPEN_STATUSES: FindingStatus[] = ['Open', 'WillFix', 'Disputed']
const ACCEPTED_STATUSES: FindingStatus[] = ['Fixed', 'WillFix', 'Accepted']

const STATUS_AFTER: Partial<Record<FindingAction, FindingStatus>> = {
  WillFix: 'WillFix',
  Fixed: 'Fixed',
  Dismiss: 'Dismissed',
  Dispute: 'Disputed',
  Defer: 'Deferred',
  NotABlocker: 'Dismissed',
}

const TEXT_REQUIRED: FindingAction[] = ['Dispute', 'Question', 'NotABlocker', 'Reply']

const PROGRESS: { node: string; stage: ReviewStage }[] = [
  { node: 'intake', stage: 'Intake' },
  { node: 'delta', stage: 'Intake' },
  { node: 'categorise', stage: 'Categorise' },
  { node: 'select', stage: 'Select' },
  { node: 'group', stage: 'Select' },
  { node: 'packs', stage: 'Review' },
]

/**
 * GitHub #280: the fake API reads only a query's free text (each word must match); qualifiers, OR, parentheses and negated terms are
 * the real server's (ReviewRunQuery), so the fake ignores them rather than matching nothing.
 */
function fakeQueryTerms(q: string | undefined): string[] {
  return (q ?? '')
    .replace(/[()]/g, ' ')
    .split(/\s+/)
    .map((t) => t.replace(/"/g, '').toLowerCase())
    .filter((t) => t.length > 0 && t !== 'or' && !t.startsWith('-') && !t.includes(':'))
}

function problem(status: 404 | 409 | 422, detail: string, errors?: Record<string, string[]>, code?: string): ApiError {
  const title = status === 404 ? 'Not Found' : status === 409 ? 'Conflict' : 'Unprocessable Entity'
  return new ApiError(status, title, { type: `https://httpstatuses.io/${status}`, title, status, detail, ...(errors ? { errors } : {}), ...(code ? { code } : {}) })
}

/** The server's limit on a close reason. */
const MAX_CLOSE_REASON = 2000

const clone = <T>(value: T): T => structuredClone(value)

/** The gate node each kind parks on in the default workflow (a parked Gate node wins). */
const FAKE_GATE_NODE: Partial<Record<GateKind, string>> = { ReviewGate: 'human-review', ApprovalGate: 'human-approve', MergeGate: 'merge-gate' }

/** The server's `ReviewOpenGateDto.TitleFor`: a readable name per kind; a custom gate node keeps its id. */
export function gateTitle(kind: GateKind, nodeId: string | null): string {
  if (kind === 'MergeGate') return 'Merge gate'
  if (kind === 'ApprovalGate') return 'Approval gate'
  if (kind === 'DisputedFindings') return 'Disputed findings'
  if (kind === 'LearnProposal') return 'Learn proposal'
  if (nodeId === 'human-review') return 'Human review (bot-round limit)'
  if (nodeId === 'human-approve') return 'Approval gate'
  return nodeId ? `Gate ${nodeId}` : 'Human review'
}

/**
 * Pages text as the server's summary and artifact reads do: `offset` counts Unicode scalars, a page holds at
 * most `limit` UTF-8 bytes (4-4,096) and keeps CRLF pairs whole, and `nextOffset` is null at the end.
 */
export function fakeTextPage(text: string, offset = 0, limit = 4096): ExecutionTextPageDto {
  if (limit < 4 || limit > 4096) throw problem(422, 'limit must be between 4 and 4096 UTF-8 bytes.', { limit: ['out of range'] })
  const scalars = Array.from(text)
  if (offset < 0 || (offset > 0 && offset >= scalars.length) || (scalars[offset - 1] === '\r' && scalars[offset] === '\n'))
    throw problem(422, 'offset must be within the text and cannot split a CRLF pair.', { offset: ['out of range'] })
  let end = offset
  let remaining = limit
  const encoder = new TextEncoder()
  while (end < scalars.length) {
    const crlf = scalars[end] === '\r' && scalars[end + 1] === '\n'
    const bytes = crlf ? 2 : encoder.encode(scalars[end]).length
    if (bytes > remaining) break
    end += crlf ? 2 : 1
    remaining -= bytes
  }
  return { text: scalars.slice(offset, end).join(''), nextOffset: end < scalars.length ? end : null }
}

export function createFakeReviewApi(options: FakeReviewApiOptions = {}): FakeReviewApi {
  const now = options.now ?? (() => Date.now())
  const latencyMs = options.latencyMs ?? 250
  const aiLatencyMs = options.aiLatencyMs ?? latencyMs * 6
  const syncDelayMs = options.syncDelayMs ?? 1500
  const progressStepMs = options.progressStepMs ?? 1500
  const actor = options.actor ?? (() => 'asmith')
  const random = options.random ?? Math.random
  /** GitHub #344: who ignores which pull request (keyed as the server keys it: repo#number, else the run), kept for the session. */
  const ignores = new Map<string, ReviewIgnoreDto[]>()
  const prKeyOf = (run: ReviewRunDetailDto) =>
    run.subject.prNumber != null ? `${run.subject.repo}#${run.subject.prNumber}`.toLowerCase() : `run:${run.id}`
  /** The fake keeps an ignore until Un-ignore (IgnoreUntil forever). */
  function ignoreFields(run: ReviewRunDetailDto) {
    const by = ignores.get(prKeyOf(run)) ?? []
    return { ignoredByMe: by.some((i) => i.login === actor().toLowerCase()), ignoreCount: by.length, ignoredBy: by, ignoreBack: null }
  }

  let runs = new Map<string, ReviewRunDetailDto>()
  let findings: ReviewFindingDto[] = []
  let meta: Record<string, RunMeta> = {}
  let polling: ReviewPollingDto = emptyPolling()
  let counter = 1
  const timers = new Set<ReturnType<typeof setTimeout>>()
  const listeners = new Set<(event: ReviewRunChangedEvent) => void>()

  const nextId = (kind: number) => seedGuid(kind, counter++)
  /** GH-62 S2 saved revisions, oldest first */
  const savedRevisions: { summary: WorkflowRevisionSummaryDto; graph: WorkflowGraphDto }[] = []
  const factory = (): ExecFactory => ({ nextId: () => nextId(ID_KIND.node), now: now() })
  const isoNow = () => new Date(now()).toISOString()

  function seed() {
    const s = createSeed(now())
    runs = new Map(s.runs.map((r) => [r.id, r]))
    findings = s.findings
    meta = s.meta
    counter = s.nextN
    for (const r of runs.values()) recompute(r)
    polling = seedPolling()
  }

  function emptyPolling(): ReviewPollingDto {
    return { enabled: false, intervalSeconds: 120, commandPrefix: '/antiphon', repos: [], running: false, lastPass: null }
  }

  /** Polling on, every seeded GitHub repo configured, and one clean pass a minute and a half ago. */
  function seedPolling(): ReviewPollingDto {
    const repos = [...new Set([...runs.values()].filter((r) => r.subject.host === 'GitHub').map((r) => r.subject.repo))].sort()
    const at = new Date(now() - 90_000).toISOString()
    return {
      enabled: true,
      intervalSeconds: 120,
      commandPrefix: '/antiphon',
      repos: repos.map((repo) => ({ repo, host: 'GitHub', baseBranches: [], includeDrafts: false, skipLabels: ['antiphon:skip'], requireLabel: null, includePaths: [], excludePaths: [], pathMatch: 'any' })),
      running: false,
      lastPass: { trigger: 'timer', startedAt: at, finishedAt: at, ok: true, repos: repos.map((repo) => passOf(repo)) },
    }
  }

  function passOf(repo: string) {
    const open = [...runs.values()].filter((r) => r.subject.repo === repo && r.status !== 'Merged' && r.status !== 'Closed').length
    return { repo, openPullRequests: open, runsStarted: 0, runsRefreshed: 0, commandsHandled: 0, error: null, pathSkipped: 0 }
  }

  function schedule(fn: () => void, ms: number) {
    const handle = setTimeout(() => {
      timers.delete(handle)
      fn()
    }, ms)
    timers.add(handle)
  }

  function clearTimers() {
    for (const t of timers) clearTimeout(t)
    timers.clear()
  }

  function emit(runId: string) {
    for (const listener of [...listeners]) {
      try {
        listener({ runId })
      } catch {
        // a listener's failure must not break the fake
      }
    }
  }

  async function respond<T>(fn: () => T): Promise<T> {
    if (latencyMs > 0) await new Promise((resolve) => setTimeout(resolve, latencyMs))
    return clone(fn())
  }

  // ---------------------------------------------------------------- derivation

  function findingsOf(runId: string): ReviewFindingDto[] {
    return findings.filter((f) => f.runId === runId)
  }

  const round4 = (usd: number) => Math.round(usd * 10_000) / 10_000

  function recompute(run: ReviewRunDetailDto) {
    const fs = findingsOf(run.id)
    run.openFindings = fs.filter((f) => OPEN_STATUSES.includes(f.status)).length
    run.openBlockers = fs.filter((f) => f.severity === 'Blocker' && OPEN_STATUSES.includes(f.status)).length
    const models: string[] = []
    for (const n of run.nodes) if (n.model && !models.includes(n.model)) models.push(n.model)
    run.models = models
    // metered HTTP calls are actual spend; seat (and one-shot) models are an API-equivalent estimate
    const actual = run.nodes.filter((n) => n.transport === 'Http').reduce((sum, n) => sum + n.costUsd, 0)
    const estimated = run.nodes.filter((n) => n.transport !== 'Http').reduce((sum, n) => sum + n.costUsd, 0)
    run.costActualUsd = round4(actual)
    run.costEstimatedUsd = round4(estimated)
    run.costUsd = round4(actual + estimated)
  }

  function touch(run: ReviewRunDetailDto) {
    run.updatedAt = isoNow()
    recompute(run)
  }

  function summaryOf(run: ReviewRunDetailDto): ReviewRunSummaryDto {
    return {
      id: run.id,
      subject: run.subject,
      status: run.status,
      stage: run.stage,
      round: run.round,
      botOnlyRounds: run.botOnlyRounds,
      needsHumanApproval: run.needsHumanApproval,
      openFindings: run.openFindings,
      openBlockers: run.openBlockers,
      models: run.models,
      costUsd: run.costUsd,
      costActualUsd: run.costActualUsd,
      costEstimatedUsd: run.costEstimatedUsd,
      blastRadius: run.blastRadius,
      startedAt: run.startedAt,
      updatedAt: run.updatedAt,
      waitingOn: run.waitingOn,
      openGate: openGateOf(run),
      ...ignoreFields(run),
    }
  }

  function requireRun(runId: string): ReviewRunDetailDto {
    const run = runs.get(runId)
    if (!run) throw problem(404, `No review run ${runId}.`)
    return run
  }

  function requireExecution(runId: string, executionId: string): NodeExecutionDto {
    const execution = requireRun(runId).nodes.find((n) => n.id === executionId)
    if (!execution) throw problem(404, `No execution ${executionId} in review run ${runId}.`)
    return execution
  }

  /** As the server: only a delegated reviewer (an Agent with a group) keeps a pack, brief and answer. */
  function noRawReason(execution: NodeExecutionDto): string | null {
    if (execution.kind !== 'Agent') return `A ${execution.kind} step keeps no raw input or output.`
    if (execution.transport === 'OneShot') return 'A one-shot CLI reviewer keeps no raw input or output.'
    return execution.itemKey ? null : `A ${execution.kind} step keeps no raw input or output.`
  }

  function rawText(execution: NodeExecutionDto, part: ExecutionArtifactPart, attempt: number | null): string | null {
    if (part.startsWith('transcript')) return null
    if (noRawReason(execution) || (attempt !== null && (part === 'pack' || attempt !== 1))) return null
    const group = execution.itemKey ?? ''
    if (part === 'pack') return `# Context pack: ${group}\n\nThe changed files and the checks for the ${group} reviewer.\n`
    if (part === 'input') return `Review the pull request as the ${group} reviewer. Read the context pack first.\n`
    return execution.status === 'Running' ? null : (execution.summary ?? 'No findings.')
  }

  function requireFinding(findingId: string): ReviewFindingDto {
    const f = findings.find((x) => x.id === findingId)
    if (!f) throw problem(404, `No finding ${findingId}.`)
    return f
  }

  function findGate(gateId: string): { run: ReviewRunDetailDto; gate: ReviewGateDto } {
    for (const run of runs.values()) {
      const gate = run.gates.find((g) => g.id === gateId)
      if (gate) return { run, gate }
    }
    throw problem(404, `No gate ${gateId}.`)
  }

  function currentIteration(run: ReviewRunDetailDto): number {
    return Math.max(0, ...run.iterations.map((i) => i.iteration), ...run.nodes.map((n) => n.iteration))
  }

  // ---------------------------------------------------------------- the viewer

  function viewer(): ReviewViewerDto {
    const login = actor()
    const person = FAKE_PEOPLE.find((p) => p.login === login)
    return { login, identity: login, loginSource: 'identity', displayName: person?.name ?? null, teams: person?.teams ?? [] }
  }

  const who = (login: string) => personName(login) ?? `@${login}`

  /**
   * Why `login` cannot decide the gate, or null. The server's rule for this slice: not the author
   * (the solo-owner exception is not modelled), not before the run reaches the gate (an escalated
   * dispute is decidable at once), not while it is assigned to someone else.
   */
  function cannotDecide(run: ReviewRunDetailDto, gate: ReviewGateDto, login: string): string | null {
    if (gate.status === 'Done') return `Already decided${gate.decidedBy ? ` by ${who(gate.decidedBy)}` : ''}.`
    if (login === run.subject.authorLogin)
      return `You're the author of ${prRef(run.subject)}: authors can't decide their own gate. Your replies still count as human involvement.`
    if (gate.kind !== 'DisputedFindings' && run.status !== 'AtGate')
      return `Pre-assigned while the run is ${RUN_STATUS_META[run.status].label.toLowerCase()}: the decision opens when the run reaches the gate.`
    if (gate.assigneeLogin && gate.assigneeLogin !== login) return `Assigned to ${who(gate.assigneeLogin)}. Take it from the queue to decide it.`
    return null
  }

  /** A gate as the current viewer sees it. */
  function viewGate(run: ReviewRunDetailDto, gate: ReviewGateDto): ReviewGateDto {
    const reason = cannotDecide(run, gate, actor())
    const canUndo = gate.decision === 'Approve' && !gate.undoneAt && run.status === 'AwaitingMerge'
      && actor().toLowerCase() !== run.subject.authorLogin.toLowerCase()
    return { ...gate, viewerCanDecide: reason === null, viewerCannotDecideReason: reason, canUndo }
  }

  function viewRun(run: ReviewRunDetailDto): ReviewRunDetailDto {
    return { ...run, gates: run.gates.map((g) => viewGate(run, g)), openGate: openGateOf(run), ...ignoreFields(run) }
  }

  /** GitHub #90, as the server's `ReviewOpenGateDto.From`: the newest gate not Done, with its readable title. */
  function openGateOf(run: ReviewRunDetailDto): ReviewOpenGateDto | null {
    const gate = run.gates.filter((g) => g.status !== 'Done').sort((a, b) => Date.parse(b.openedAt) - Date.parse(a.openedAt))[0]
    if (!gate) return null
    const nodeId = gateNodeOf(run)?.nodeId ?? FAKE_GATE_NODE[gate.kind] ?? null
    return { id: gate.id, kind: gate.kind, nodeId, title: gateTitle(gate.kind, nodeId), assignee: gate.assigneeDisplayName ?? gate.assigneeLogin, openedAt: gate.openedAt, assigneeLogin: gate.assigneeLogin ?? null, addressedTo: [], addressedPersonally: [] }
  }

  // ---------------------------------------------------------------- findings

  function responseError(f: ReviewFindingDto, r: FindingResponseRequest): string | null {
    if (f.status === 'Outdated') return `${f.key} is outdated: the code it anchored to has changed.`
    if (r.action === 'Dismiss' && (!r.reasonCategory || !r.scope)) return 'A dismissal needs a reason and a scope.'
    if (r.action === 'NotABlocker' && f.severity !== 'Blocker') return '"Not a blocker" applies to blockers only.'
    if (TEXT_REQUIRED.includes(r.action) && !r.text?.trim()) return `${r.action === 'NotABlocker' ? 'Not a blocker' : r.action} needs text.`
    return null
  }

  function applyResponse(f: ReviewFindingDto, r: FindingResponseRequest) {
    const login = actor()
    const next = STATUS_AFTER[r.action]
    if (next) f.status = next
    const event: FindingEventDto = {
      id: nextId(ID_KIND.event),
      action: r.action,
      actorLogin: login,
      actorDisplayName: personName(login),
      reasonCategory: r.reasonCategory ?? (r.action === 'NotABlocker' ? 'FalsePositive' : null),
      scope: r.scope ?? null,
      text: r.text?.trim() || null,
      syncState: f.posted ? 'Pending' : 'NotApplicable',
      createdAt: isoNow(),
    }
    f.events.push(event)
    if (!f.posted) return
    f.syncState = 'Pending'
    schedule(() => {
      event.syncState = 'Synced'
      settleSync(f)
      if (r.action === 'Question') {
        f.events.push({
          id: nextId(ID_KIND.event),
          action: 'Reply',
          actorLogin: BOT_LOGIN,
          actorDisplayName: 'Antiphon',
          reasonCategory: null,
          scope: null,
          text: 'Answered from the pack context: the reviewer saw the same code at the reviewed SHA. (Fake API reply.)',
          syncState: 'Synced',
          createdAt: isoNow(),
        })
      }
      const run = runs.get(f.runId)
      if (run) touch(run)
      emit(f.runId)
    }, syncDelayMs)
  }

  /** GitHub #363: as the server's retry routes, Failed events go back to Pending and then sync; refresh does not do this. */
  function retrySync(f: ReviewFindingDto): number {
    const failed = f.events.filter((e) => e.syncState === 'Failed')
    if (failed.length === 0) return 0
    for (const e of failed) e.syncState = 'Pending'
    f.syncIssue = null
    settleSync(f)
    schedule(() => {
      for (const e of failed) {
        e.syncState = 'Synced'
        e.syncIssue = null
      }
      settleSync(f)
      const run = runs.get(f.runId)
      if (run) touch(run)
      emit(f.runId)
    }, syncDelayMs)
    return failed.length
  }

  function settleSync(f: ReviewFindingDto) {
    if (!f.posted) return
    f.syncState = f.events.some((e) => e.syncState === 'Failed')
      ? 'Failed'
      : f.events.some((e) => e.syncState === 'Pending')
        ? 'Pending'
        : 'Synced'
  }

  // ---------------------------------------------------------------- rounds

  function exec(nodeId: string, iteration: number, status: 'Running' | 'Waiting' | 'Succeeded' | 'Pending', extra: Parameters<typeof makeExec>[6] = {}): NodeExecutionDto {
    return makeExec(factory(), nodeId, iteration, status, status === 'Pending' ? null : 0, status === 'Succeeded' ? 0 : null, extra)
  }

  function complete(n: NodeExecutionDto, summary: string) {
    n.status = 'Succeeded'
    n.completedAt = isoNow()
    n.summary = summary
  }

  const STEP_SUMMARY: Record<string, string> = {
    intake: 'head pinned · mirror fetched · config read at base',
    delta: 'delta since the last reviewed head',
    categorise: 'unchanged categories',
    select: 'checks re-selected for the new round',
    group: 'groups rebuilt',
    packs: 'packs rebuilt with the steer in the shared prefix',
  }

  const STEP_MODEL: Record<string, { model: ModelKey; inputTokens: number; outputTokens: number }> = {
    categorise: { model: 'jev', inputTokens: 19_400, outputTokens: 300 },
    select: { model: 'jev', inputTokens: 38_000, outputTokens: 1_200 },
  }

  /** Walks a new iteration through intake → packs → the reviewer fan-out, one step per tick. */
  function progress(runId: string, iteration: number, index: number) {
    schedule(() => {
      const run = runs.get(runId)
      if (!run || run.status === 'Closed' || run.status === 'SkippedBudget' || currentIteration(run) !== iteration) return
      const step = PROGRESS[index]
      const live = run.nodes.find((n) => n.iteration === iteration && n.nodeId === step.node)
      if (live) complete(live, STEP_SUMMARY[step.node] ?? '')
      if (run.status === 'Queued') run.status = 'Running'
      const next = PROGRESS[index + 1]
      if (next) {
        run.stage = next.stage
        run.nodes.push(exec(next.node, iteration, 'Running', { ...STEP_MODEL[next.node], summary: 'running' }))
        touch(run)
        emit(runId)
        progress(runId, iteration, index + 1)
        return
      }
      // fan out: every reviewer starts; all but the last finish on the following ticks
      const plan = meta[runId]?.reviewers ?? []
      run.stage = 'Review'
      run.nodes.push(exec('review', iteration, 'Running', { summary: `0/${plan.length} reviewers done · policy all` }))
      const reviewers = plan.map((r) =>
        exec('reviewer', iteration, 'Running', { model: r.model, inputTokens: 57_000, outputTokens: 1_100, itemKey: r.group, summary: `${r.group}: running` }),
      )
      run.nodes.push(...reviewers)
      touch(run)
      emit(runId)
      finishReviewers(runId, iteration, reviewers.map((r) => r.id))
    }, progressStepMs)
  }

  function finishReviewers(runId: string, iteration: number, ids: string[]) {
    if (ids.length <= 1) return
    schedule(() => {
      const run = runs.get(runId)
      if (!run || currentIteration(run) !== iteration) return
      const n = run.nodes.find((x) => x.id === ids[0])
      if (n && n.status === 'Running') {
        const group = n.itemKey ?? 'group'
        n.outputTokens = 2_600
        n.costUsd = Math.round(((n.inputTokens * FAKE_MODELS[modelKeyOf(n.model)].inPerM + n.outputTokens * FAKE_MODELS[modelKeyOf(n.model)].outPerM) / 1e6) * 10_000) / 10_000
        complete(n, `${group}: 0 findings · every assigned check accounted for`)
        const fan = run.nodes.find((x) => x.iteration === iteration && x.nodeId === 'review')
        const all = run.nodes.filter((x) => x.iteration === iteration && x.nodeId === 'reviewer')
        if (fan) fan.summary = `${all.filter((x) => x.status === 'Succeeded').length}/${all.length} reviewers done · policy all`
      }
      touch(run)
      emit(runId)
      finishReviewers(runId, iteration, ids.slice(1))
    }, progressStepMs)
  }

  function modelKeyOf(model: string | null): ModelKey {
    const hit = (Object.keys(FAKE_MODELS) as ModelKey[]).find((k) => FAKE_MODELS[k].model === model)
    return hit ?? 'sonnet'
  }

  /** A new iteration of the current round: recorded in `iterations[]`, then walked by `progress`. */
  function startIteration(run: ReviewRunDetailDto, trigger: ReviewIterationTrigger) {
    const iteration = currentIteration(run) + 1
    run.iterations.push({ iteration, round: run.round, trigger, startedAt: isoNow(), baseSha: run.subject.baseSha, headSha: run.subject.headSha })
    run.nodes.push(exec('intake', iteration, 'Running', { summary: 'running' }))
    progress(run.id, iteration, 0)
  }

  // ---------------------------------------------------------------- gates

  function gateNodeOf(run: ReviewRunDetailDto): NodeExecutionDto | undefined {
    const it = currentIteration(run)
    return run.nodes.find((n) => n.iteration === it && n.kind === 'Gate' && n.status === 'Waiting')
  }

  function teamMembers(teamKey: string | null): string[] {
    return FAKE_PEOPLE.filter((p) => !p.service && teamKey !== null && p.teams.includes(teamKey)).map((p) => p.login)
  }

  function queueItem(run: ReviewRunDetailDto, gate: ReviewGateDto): QueueItemDto {
    const age = Math.max(0, Math.round((now() - Date.parse(gate.openedAt)) / 60_000))
    const sla = FAKE_TEAM_SLA_MINUTES[gate.teamKey ?? ''] ?? 480
    const ratio = age / sla
    const slaState: SlaState = ratio >= 1 ? 'Breached' : ratio >= 0.75 ? 'Warn' : 'Ok'
    return { gate: viewGate(run, gate), run: summaryOf(run), ageWorkingMinutes: age, slaWorkingMinutes: sla, slaState }
  }

  const passed = (gate: ReviewGateDto, login: string) => gate.passes.some((p) => p.login === login)

  // ---------------------------------------------------------------- the API

  seed()

  const api: FakeReviewApi = {
    subscribe(listener) {
      listeners.add(listener)
      return () => listeners.delete(listener)
    },
    reset() {
      clearTimers()
      seed()
      for (const id of runs.keys()) emit(id)
    },
    clear() {
      clearTimers()
      runs = new Map()
      findings = []
      meta = {}
      polling = emptyPolling()
    },
    dispose() {
      clearTimers()
    },

    listRuns: (filter: ReviewRunFilter = {}) =>
      respond((): ReviewRunListResult => {
        const terms = fakeQueryTerms(filter.q)
        const statuses = filter.statuses?.length ? filter.statuses : filter.status ? [filter.status] : []
        const matching = [...runs.values()]
          .filter((r) => statuses.length === 0 || statuses.includes(r.status))
          .filter((r) => !filter.stage || r.stage === filter.stage)
          .filter((r) => !filter.gate || openGateOf(r)?.kind === filter.gate)
          .filter((r) => !filter.repo || r.subject.repo === filter.repo || r.subject.repo.endsWith(`/${filter.repo}`))
          // GitHub #165: the eval label filters (the fake runs carry none, so any eval filter leaves them out)
          .filter((r) => {
            if (!filter.eval && !filter.suite && !filter.evalCase && !filter.variant) return true
            const e = (r as { eval?: ReviewRunEvalDto | null }).eval
            return (
              !!e &&
              (!filter.eval || e.evalId === filter.eval) &&
              (!filter.suite || e.suite === filter.suite) &&
              (!filter.evalCase || e.case === filter.evalCase) &&
              (!filter.variant || e.variant === filter.variant)
            )
          })
          .filter(
            (r) =>
              terms.length === 0 ||
              terms.every((term) =>
                `${r.subject.repo}#${r.subject.prNumber} ${r.subject.title} ${r.subject.authorLogin} ${r.subject.authorDisplayName ?? ''} ${r.subject.openedByLogin} ${r.subject.headRef}`
                  .toLowerCase()
                  .includes(term),
              ),
          )
          .sort((a, b) => Date.parse(b.updatedAt) - Date.parse(a.updatedAt))
        // GitHub #116: the server's active/finished split, with the default failed window.
        const finished = matching.filter((r) => isFinishedRun(r, now())).length
        const activeOnly = !!filter.active
        const items = (activeOnly ? matching.filter((r) => !isFinishedRun(r, now())) : matching).map(summaryOf)
        return { items, total: items.length, activeOnly, finished, finishedHidden: activeOnly ? finished : 0, failedActiveDays: DEFAULT_FAILED_ACTIVE_DAYS }
      }),

    getKpis: () =>
      respond((): ReviewKpisDto => {
        const all = [...runs.values()]
        const done = all.filter((r) => r.status === 'Approved' || r.status === 'AwaitingMerge' || r.status === 'Merged')
        const basis = done.length > 0 ? done : all
        const dayAgo = now() - 24 * 60 * 60_000
        const nodes = all.flatMap((r) => r.nodes)
        const costToday = nodes.filter((n) => n.startedAt && Date.parse(n.startedAt) >= dayAgo).reduce((s, n) => s + n.costUsd, 0)
        const totalCost = all.reduce((s, r) => s + r.costUsd, 0)
        const accepted = findings.filter((f) => ACCEPTED_STATUSES.includes(f.status)).length
        const usage = new Map<string, ModelUsageDto>()
        for (const n of nodes) {
          if (!n.model) continue
          const u = usage.get(n.model) ?? { model: n.model, provider: n.provider ?? 'unknown', transport: n.transport ?? 'Http', calls: 0, costUsd: 0 }
          u.calls++
          u.costUsd = Math.round((u.costUsd + n.costUsd) * 10_000) / 10_000
          usage.set(n.model, u)
        }
        return {
          inReview: all.filter((r) => r.status === 'Queued' || r.status === 'Running').length,
          waitingOnHumans: all.filter((r) => r.waitingOn === 'Humans').length,
          averageRounds: Math.round((basis.reduce((s, r) => s + r.round, 0) / Math.max(1, basis.length)) * 10) / 10,
          costTodayUsd: Math.round(costToday * 10_000) / 10_000,
          costPerAcceptedFindingUsd: accepted > 0 ? Math.round((totalCost / accepted) * 10_000) / 10_000 : null,
          modelUsage: [...usage.values()].sort((a, b) => b.costUsd - a.costUsd),
        }
      }),

    createRun: (request: CreateReviewRunRequest) =>
      respond(() => {
        if (!request.repo?.trim()) throw problem(422, 'A repo is required.', { repo: ['A repo is required.'] })
        const n = counter++
        const id = seedGuid(ID_KIND.run, 0x10000 + n)
        const login = actor()
        // the PR as the code host has it (the title "New review" showed), when the request names one
        const pr = request.host === 'GitHub' && request.prNumber ? resolveFakeIntake(`${request.repo.trim()}#${request.prNumber}`, [...runs.values()].map(summaryOf)) : null
        const run: ReviewRunDetailDto = {
          id,
          subject: {
            id: seedGuid(ID_KIND.subject, 0x10000 + n),
            host: request.host,
            repo: request.repo.trim(),
            prNumber: request.prNumber ?? null,
            title: request.title?.trim() || pr?.title || (request.prNumber ? `${request.repo}#${request.prNumber}` : `${request.repo} (manual)`),
            url: request.host === 'GitHub' && request.prNumber ? `https://github.com/${request.repo}/pull/${request.prNumber}` : null,
            authorLogin: login,
            authorDisplayName: personName(login),
            authorResolvedBy: null,
            openedByLogin: login,
            baseRef: pr?.baseRef ?? 'main',
            headRef: pr?.headRef ?? 'manual',
            baseSha: request.baseSha ?? '0000000',
            headSha: request.headSha ?? '0000000',
            owners: [],
          },
          status: 'Queued',
          stage: 'Intake',
          round: 1,
          botOnlyRounds: 0,
          needsHumanApproval: null,
          openFindings: 0,
          openBlockers: 0,
          models: [],
          costUsd: 0,
          costActualUsd: 0,
          costEstimatedUsd: 0,
          blastRadius: null,
          startedAt: isoNow(),
          updatedAt: isoNow(),
          waitingOn: 'Bot',
          categories: [],
          workflowRevisionId: DEFAULT_WORKFLOW.revisionId,
          iterations: [],
          nodes: [],
          gates: [],
        }
        meta[id] = { teamKey: '', reviewers: [{ group: 'general', model: 'sonnet' }], verifyModel: 'haiku', headSha: run.subject.headSha }
        runs.set(id, run)
        startIteration(run, 'manual')
        emit(id)
        return viewRun(run)
      }),

    resolveIntake: async (text): Promise<ReviewIntakeResolutionDto> => {
      if (!text?.trim()) {
        await respond(() => null)
        throw problem(422, 'Say what you want reviewed.', { text: ['Say what you want reviewed.'] })
      }
      // read against the runs as they are now; a model (the text or the title) takes visibly longer
      const result = resolveFakeIntake(text, [...runs.values()].map(summaryOf))
      const wait = fakeIntakeUsedModel(result) ? aiLatencyMs : latencyMs
      if (wait > 0) await new Promise((resolve) => setTimeout(resolve, wait))
      return clone(result)
    },

    getRun: (runId) => respond(() => viewRun(requireRun(runId))),

    getExecutionSummaryPage: (runId, executionId, offset, limit) =>
      respond(() => {
        const summary = requireExecution(runId, executionId).summary
        if (summary === null) throw problem(404, `No summary for execution ${executionId}.`)
        return fakeTextPage(summary, offset, limit)
      }),

    listExecutionArtifacts: (runId, executionId) =>
      respond((): ExecutionArtifactsDto => {
        const execution = requireExecution(runId, executionId)
        const none = noRawReason(execution)
        const items: ExecutionArtifactDto[] = none
          ? (['input', 'output'] as const).map((part) => ({ part, attempt: null, taskId: null, available: false, reason: none }))
          : [
              { part: 'pack', attempt: null, taskId: null, available: true, reason: null },
              { part: 'input', attempt: 1, taskId: execution.id, available: true, reason: null },
              { part: 'output', attempt: 1, taskId: execution.id, available: execution.status !== 'Running', reason: execution.status === 'Running' ? 'pending' : null },
            ]
        return { executionId, kind: execution.kind, items }
      }),

    getExecutionArtifactPage: (runId, executionId, part, attempt, offset, limit) =>
      respond(() => {
        const text = rawText(requireExecution(runId, executionId), part, attempt)
        if (text === null) throw problem(404, `No ${part} for execution ${executionId}.`)
        return fakeTextPage(text, offset, limit)
      }),

    listExecutionTranscripts: (runId, executionId) => respond(() => {
      requireExecution(runId, executionId)
      return []
    }),
    getExecutionTranscriptEvents: (runId, executionId) => respond(() => {
      requireExecution(runId, executionId)
      throw problem(404, `No transcript for execution ${executionId}.`)
    }),
    // GitHub #147: the fake keeps no transcripts, so every execution answers with the same synthetic one-shot trace
    // (a chat call with thinking and a compaction, a sub-agent with a failed tool call), with text only on request.
    getExecutionTrace: (runId, executionId, { content }) => respond(() => {
      requireExecution(runId, executionId)
      return otlpDocument(oneShotReviewerSpans(content, executionId))
    }),

    listFindings: (runId, status) =>
      respond((): ListResult<ReviewFindingDto> => {
        requireRun(runId)
        const items = findingsOf(runId)
          .filter((f) => !status || f.status === status)
          .sort((a, b) => Number(a.key.slice(1)) - Number(b.key.slice(1)))
        return { items, total: items.length }
      }),

    listDroppedFindings: (runId) =>
      respond(() => {
        requireRun(runId)
        return { items: [] }
      }),

    getContextLookups: (runId) =>
      respond(() => {
        requireRun(runId)
        return {
          runId,
          summary: { lookups: 0, reads: 0, heldReads: 0, changedReads: 0, unchangedReads: 0, greps: 0, globs: 0, repeated: 0 },
          iterations: [],
        }
      }),

    reconcileRun: (runId) =>
      respond(() => {
        requireRun(runId)
        return { verdicts: [] }
      }),
    refreshRun: (runId) =>
      respond(() => {
        const run = requireRun(runId)
        // contract v0.2: a failed run with an unchanged head (the fake never sees a push) is rechecked
        if (run.status === 'Failed') {
          run.status = 'Running'
          run.stage = 'Intake'
          run.waitingOn = 'Bot'
          startIteration(run, 'recheck')
        }
        touch(run)
        emit(runId)
        return undefined
      }),

    // GitHub #320: as the server, only the fix check: each open finding gets a verdict at the head, here one leaning fixed below the bar.
    checkFixes: (runId) =>
      respond(() => {
        const run = requireRun(runId)
        if (run.status === 'Closed' || run.status === 'Merged' || run.subject.prNumber === null || run.dryRun)
          throw problem(409, 'Check fixes needs an active, live pull request review.')
        if (run.status === 'Queued' || run.status === 'Running') throw problem(409, 'Wait for the current review to finish before checking fixes.')
        const head = run.subject.headSha
        const open = findingsOf(runId).filter((f) => f.status === 'Open' || f.status === 'WillFix' || f.status === 'Disputed')
        for (const f of open)
          f.fixCheck = {
            verdict: 'unverified', leaning: 'fixed', confidence: 0.65, threshold: 0.8, commit: null,
            citation: f.lineStart !== null ? `${f.filePath}:${f.lineStart}` : null, head, detail: null, excerpt: f.hunk, checkedAt: isoNow(),
            decision: null, decidedBy: null, decidedAt: null, canDecide: true,
          }
        touch(run)
        emit(runId)
        return {
          method: 'fake', note: null, since: head, head,
          verdicts: open.map((f) => ({ key: f.key, verdict: 'unverified' as const, confidence: 0.65, leaning: 'fixed' })),
        }
      }),

    requestRound: (runId, request: ReviewRoundRequest) =>
      respond(() => {
        const run = requireRun(runId)
        if (run.status === 'Closed' || run.status === 'Merged' || run.status === 'SkippedBudget') throw problem(409, `Review run ${runId} is ${run.status}; it takes no more rounds.`)
        if (run.status === 'AtGate' || gateNodeOf(run))
          throw problem(409, `Review run ${runId} is waiting at its gate. Ask for another round with a steer prompt from the gate instead.`)
        if (run.status === 'Queued' || run.status === 'Running')
          throw problem(409, `Review run ${runId} is already reviewing round ${run.round}; ask again once it waits for fixes or a merge.`)
        const who = actor()
        const steer = request.steerPrompt?.trim() || null
        const it = currentIteration(run)
        const parked = run.nodes.find((n) => n.iteration === it && n.kind === 'Wait' && n.status === 'Waiting')
        if (parked) {
          complete(parked, `recheck: requested by ${who}${steer ? ` · steer: ${steer}` : ''}`)
          parked.outcome = 'recheck'
        }
        run.botOnlyRounds = 0
        run.stoppedRound = null
        run.status = 'Running'
        run.stage = 'Intake'
        run.waitingOn = 'Bot'
        startIteration(run, 'recheck')
        touch(run)
        emit(runId)
        return viewRun(run)
      }),

    // CARD-2540: the fake keeps the pause on the run; it starts no automatic rounds either way.
    pauseRun: (runId, request) =>
      respond(() => {
        const run = requireRun(runId)
        if (run.dryRun) throw problem(409, `Review run ${runId} is a dry run; it takes no automatic rounds to pause.`)
        if (run.status === 'Closed' || run.status === 'Merged' || run.status === 'SkippedBudget') throw problem(409, `Review run ${runId} is ${run.status}; it takes no more rounds.`)
        run.paused = { by: actor(), at: isoNow(), reason: request.reason?.trim() || null, until: request.until ?? null }
        touch(run)
        emit(runId)
        return viewRun(run)
      }),

    resumeRun: (runId) =>
      respond(() => {
        const run = requireRun(runId)
        run.paused = null
        touch(run)
        emit(runId)
        return viewRun(run)
      }),

    runAbout: (runId) => respond(() => {
      const { prNumber, headSha } = requireRun(runId).subject
      return { headSha, current: true, lines: ABOUT[prNumber ?? 0] ?? [] }
    }),

    recordVisit: (runId) => respond(() => ({ lastOpenedAt: LAST_OPENED[requireRun(runId).subject.prNumber ?? 0]?.(now()) ?? null })),

    // GitHub #344: per person, per pull request; the run itself does not change.
    setIgnored: (runId, ignore) =>
      respond(() => {
        const run = requireRun(runId)
        const key = prKeyOf(run)
        const me = actor().toLowerCase()
        const others = (ignores.get(key) ?? []).filter((i) => i.login !== me)
        ignores.set(key, ignore ? [...others, { login: me, displayName: null, at: isoNow() }] : others)
        emit(runId)
        return summaryOf(run)
      }),

    stopRound: (runId, request: CloseReviewRunRequest) =>
      respond(() => {
        const run = requireRun(runId)
        if (run.status !== 'Queued' && run.status !== 'Running') throw problem(409, `Review run ${runId} is ${run.status}; no round is running.`, undefined, 'review_round_not_running')
        const reason = request.reason?.trim() || null
        const summary = `Round ${run.round} stopped by ${actor()}${reason ? `: ${reason}` : ''}`
        for (const n of run.nodes.filter((x) => x.status === 'Pending' || x.status === 'Running')) {
          n.status = 'Skipped'
          n.completedAt = isoNow()
          n.summary = summary
        }
        run.nodes.push(exec('await-fixes', currentIteration(run), 'Waiting', { summary }))
        run.stoppedRound = { round: run.round, by: actor(), at: isoNow(), reason }
        run.status = 'AwaitingFixes'
        run.stage = 'AwaitingFixes'
        run.waitingOn = 'Author'
        touch(run)
        emit(runId)
        return viewRun(run)
      }),

    closeRun: (runId, request: CloseReviewRunRequest) =>
      respond(() => {
        const why = request.reason?.trim() || `closed by ${actor()}`
        if (why.length > MAX_CLOSE_REASON)
          throw problem(422, `A close reason is at most ${MAX_CLOSE_REASON} characters.`, { reason: [`A close reason is at most ${MAX_CLOSE_REASON} characters.`] })
        const run = requireRun(runId)
        if (run.status === 'Closed') return viewRun(run)
        if (run.status === 'Merged') throw problem(409, `Review run ${runId} is Merged; a merged run stays merged.`, undefined, 'review_run_finished')
        if (run.status === 'SkippedBudget') throw problem(409, `Review run ${runId} is SkippedBudget; a spend-skipped run stays skipped.`, undefined, 'review_run_finished')
        const at = isoNow()
        for (const gate of run.gates.filter((g) => g.status !== 'Done')) {
          gate.status = 'Done'
          gate.decidedAt = at
          gate.reasons = [...gate.reasons, `closed: ${why}`]
        }
        for (const n of run.nodes.filter((x) => x.status === 'Pending' || x.status === 'Running' || x.status === 'Waiting')) {
          n.status = 'Skipped'
          n.completedAt = at
          n.summary = n.summary ? `${n.summary}\nclosed: ${why}` : `closed: ${why}`
        }
        run.status = 'Closed'
        run.stage = 'Done'
        run.waitingOn = null
        touch(run)
        emit(runId)
        return viewRun(run)
      }),

    // GitHub #88/#145: the fake never sees a push, so a recorded review is never stale here.
    publishDryRun: (runId, approve) =>
      respond(() => {
        const run = requireRun(runId)
        if (!run.dryRun || run.subject.prNumber === null)
          throw problem(409, 'Only a dry run of a pull request can be published.', undefined, 'review_not_a_dry_run')
        const writes = run.dryRunWrites ?? []
        const review = [...writes].reverse().find((w) => w.kind === 'review')
        const approval = approve && writes.some((w) => w.kind === 'approve') && !writes.some((w) => w.kind === 'published-approval')
        if (!review && !approval) throw problem(409, 'The dry run recorded no review to publish.', undefined, 'review_dry_run_nothing_recorded')
        const reviewPosted = !review || writes.some((w) => w.kind === 'published')
        if (reviewPosted && !approval) throw problem(409, 'The recorded review was already published.', undefined, 'review_dry_run_published')
        const at = isoNow()
        const sha = review?.sha ?? run.subject.headSha
        run.dryRunWrites = [
          ...writes,
          ...(reviewPosted ? [] : [{ at, kind: 'published', sha, summary: `published review fake with ${review?.comments?.length ?? 0} comments (by ${actor()})` }]),
          ...(approval ? [{ at, kind: 'published-approval', sha, summary: `published the approval (by ${actor()})` }] : []),
        ]
        touch(run)
        emit(runId)
        return viewRun(run)
      }),

    // GitHub #145: the fake has no executor walk to resume, so a promoted run parks awaiting fixes at once.
    promoteDryRun: (runId, approve) =>
      respond(() => {
        const run = requireRun(runId)
        if (!run.dryRun || run.subject.prNumber === null)
          throw problem(409, 'Only a dry run of a pull request can be promoted.', undefined, 'review_not_a_dry_run')
        const writes = run.dryRunWrites ?? []
        if (!approve && writes.some((w) => w.kind === 'approve') && !writes.some((w) => w.kind === 'published-approval'))
          throw problem(409, 'The dry run approved the PR; send approve=true.', undefined, 'review_dry_run_approval_required')
        const at = isoNow()
        const sha = run.subject.headSha
        run.dryRunWrites = [
          ...writes,
          ...(writes.some((w) => w.kind === 'review') && !writes.some((w) => w.kind === 'published') ? [{ at, kind: 'published', sha, summary: `published review fake (by ${actor()})` }] : []),
          ...(approve && writes.some((w) => w.kind === 'approve') && !writes.some((w) => w.kind === 'published-approval')
            ? [{ at, kind: 'published-approval', sha, summary: `published the approval (by ${actor()})` }]
            : []),
          { at, kind: 'promoted', sha, summary: `promoted to a live run (by ${actor()})` },
        ]
        run.dryRun = false
        run.status = 'AwaitingFixes'
        run.stage = 'AwaitingFixes'
        run.waitingOn = 'Author'
        touch(run)
        emit(runId)
        return viewRun(run)
      }),

    // GitHub #145: the fake's PRs are always open and never move, so every unposted dry run is publishable.
    publishDryRuns: (request) =>
      respond(() => {
        const items: DryRunPublishItemDto[] = []
        for (const run of [...runs.values()].sort((a, b) => Date.parse(b.startedAt) - Date.parse(a.startedAt))) {
          if (!run.dryRun || run.subject.prNumber === null || run.status !== 'Closed') continue
          if (request.repo && run.subject.repo.toLowerCase() !== request.repo.toLowerCase()) continue
          const writes = run.dryRunWrites ?? []
          const review = [...writes].reverse().find((w) => w.kind === 'review')
          const pending = [
            ...(review && !writes.some((w) => w.kind === 'published') ? [`review with ${review.comments?.length ?? 0} inline comments`] : []),
            ...(request.approve && writes.some((w) => w.kind === 'approve') && !writes.some((w) => w.kind === 'published-approval') ? ['approval'] : []),
          ]
          const outcome = run.openFindings > 0 ? 'findings' : 'clean'
          if (pending.length === 0 || (request.outcome && request.outcome !== 'any' && request.outcome !== outcome)) continue
          if (request.maxAgeDays && Date.parse(run.startedAt) < now() - request.maxAgeDays * 86_400_000) continue
          if (!request.preview) {
            const at = isoNow()
            const sha = review?.sha ?? run.subject.headSha
            run.dryRunWrites = [
              ...writes,
              ...(pending.some((p) => p.startsWith('review')) ? [{ at, kind: 'published', sha, summary: `published review fake (by ${actor()})` }] : []),
              ...(pending.includes('approval') ? [{ at, kind: 'published-approval', sha, summary: `published the approval (by ${actor()})` }] : []),
            ]
            touch(run)
            emit(run.id)
          }
          items.push({
            runId: run.id, repo: run.subject.repo, prNumber: run.subject.prNumber, title: run.subject.title, headSha: run.subject.headSha,
            startedAt: run.startedAt, outcome, openFindings: run.openFindings, writes: pending,
            result: request.preview ? 'would-publish' : 'published', detail: null,
          })
        }
        const count = (result: string) => items.filter((i) => i.result === result).length
        return {
          preview: !!request.preview, approve: !!request.approve, items, wouldPublish: count('would-publish'), published: count('published'),
          skippedStale: 0, skippedClosed: 0, skippedOther: 0, failed: 0, truncated: false,
        }
      }),

    getTriggers: () =>
      respond(() => ({
        enabled: false, healthy: false, state: 'off' as const, lastMessageAt: null, lastConsumeAt: null, lag: 0, lastError: null,
        decodeFailures: 0, partitionLag: {}, lastCatchUpAt: null, lastCatchUpReason: null, handled: {}, ignored: {}, failed: {},
        unrecognised: 0, fallbackPolls: 0, missed: 0, late: 0,
        pollingIntervalSeconds: polling.intervalSeconds,
      })),
    getPolling: () => respond((): ReviewPollingDto => polling),

    pollNow: () =>
      respond((): ReviewPollingDto => {
        // the fake has no code host: a pass finds nothing new
        const at = isoNow()
        polling = { ...polling, running: false, lastPass: { trigger: 'manual', startedAt: at, finishedAt: at, ok: true, repos: polling.repos.map((r) => passOf(r.repo)) } }
        return polling
      }),

    respondToFinding: (findingId, request) =>
      respond(() => {
        const f = requireFinding(findingId)
        const error = responseError(f, request)
        if (error) throw problem(error.includes('outdated') ? 409 : 422, error, { [f.key]: [error] })
        applyResponse(f, request)
        const run = requireRun(f.runId)
        touch(run)
        emit(run.id)
        return f
      }),

    // GitHub #320: as the server, Confirm fixed closes the finding with the person recorded; Still present replies and reopens a will-fix.
    decideFixVerdict: (findingId, decision) =>
      respond(() => {
        const f = requireFinding(findingId)
        const check = f.fixCheck
        if (!check?.canDecide) throw problem(409, `${f.key} has no unconfirmed fix-check verdict to answer.`)
        const said = `The fix check at \`${check.head.slice(0, 7)}\` said looks addressed (p=${(check.confidence ?? 0).toFixed(2)}, below the ${check.threshold.toFixed(2)} bar)`
        if (decision === 'fixed') applyResponse(f, { action: 'Fixed', text: `Confirmed fixed. ${said}.` })
        else {
          const reopen = f.status === 'WillFix' || f.status === 'Fixed'
          applyResponse(f, { action: 'Reply', text: `Still present. ${said}; the code still has the problem.` })
          if (reopen) f.status = 'Open'
        }
        const login = actor()
        f.fixCheck = { ...check, decision, decidedBy: personName(login) ?? login, decidedAt: isoNow(), canDecide: false }
        const run = requireRun(f.runId)
        touch(run)
        emit(run.id)
        return f
      }),

    // GitHub #190: as the server, a correction overlays the event's classification and keeps the classifier's reading.
    correctReplyIntent: (findingId, eventId, request: ReplyIntentCorrectionRequest) =>
      respond(() => {
        const f = requireFinding(findingId)
        const event = f.events.find((e) => e.id === eventId)
        if (!event) throw problem(404, `Review finding event ${eventId} was not found.`)
        if (!event.intent) throw problem(409, `Event ${eventId} is not a classified reply.`)
        const keeps = !!request.standingInstruction || request.outcome === 'StandingInstruction' || request.outcome === 'WrongDirection'
        const scope = keeps ? (request.scope ?? event.intent.scope ?? 'Repo') : null
        event.intent = {
          outcome: request.outcome,
          standingInstruction: !!request.standingInstruction || request.outcome === 'StandingInstruction',
          confidence: null,
          instruction: keeps ? request.instruction?.trim() || event.intent.instruction : null,
          scope,
          scopePath: scope === 'Path' ? request.scopePath?.trim() || event.intent.scopePath : null,
          classifier: 'user',
          classified: event.intent.classified ?? event.intent,
          correctedBy: actor(),
          correctedAt: isoNow(),
        }
        emit(f.runId)
        return f
      }),

    retryFindingSync: (findingId) =>
      respond(() => {
        const f = requireFinding(findingId)
        const reset = retrySync(f)
        emit(f.runId)
        return { reset, handled: 0 }
      }),

    retryRunSync: (runId) =>
      respond(() => {
        requireRun(runId)
        const reset = findingsOf(runId).reduce((n, f) => n + retrySync(f), 0)
        emit(runId)
        return { reset, handled: 0 }
      }),

    respondToRun: (runId, responses: RunFindingResponse[]) =>
      respond(() => {
        const run = requireRun(runId)
        if (responses.length === 0) throw problem(422, 'A review needs at least one response.')
        const errors: Record<string, string[]> = {}
        let conflict = false
        const targets = responses.map((r) => {
          const f = findings.find((x) => x.id === r.findingId && x.runId === runId)
          if (!f) {
            errors[r.findingId] = [`Finding ${r.findingId} is not on this run.`]
            return null
          }
          const error = responseError(f, r)
          if (error) {
            errors[f.key] = [error]
            if (error.includes('outdated')) conflict = true
          }
          return f
        })
        const keys = Object.keys(errors)
        if (keys.length > 0) throw problem(conflict ? 409 : 422, `${keys.length} response${keys.length === 1 ? '' : 's'} could not be posted: ${Object.values(errors).flat().join(' ')}`, errors)
        responses.forEach((r, i) => applyResponse(targets[i]!, r))
        touch(run)
        emit(runId)
        return { items: targets.filter((f): f is ReviewFindingDto => !!f) }
      }),

    getQueue: (scope: QueueScope, login?: string, q?: string) =>
      respond((): ListResult<QueueItemDto> => {
        const terms = fakeQueryTerms(q)
        const who = login ?? actor()
        const teams = FAKE_PEOPLE.find((p) => p.login === who)?.teams ?? []
        const items: QueueItemDto[] = []
        for (const run of runs.values()) {
          for (const gate of run.gates) {
            if (gate.status === 'Done') continue
            const inTeam = gate.teamKey !== null && teams.includes(gate.teamKey)
            // GitHub #288: the viewer's own PRs are under My PRs, never under Mine or My teams.
            const own = run.subject.authorLogin === who
            const include =
              scope === 'All' ||
              (scope === 'MyPrs' && own) ||
              (scope === 'Teams' && inTeam && !own) ||
              (scope === 'Mine' && !own && (gate.assigneeLogin === who || (gate.assigneeLogin === null && inTeam && !passed(gate, who))))
            const text = `${run.subject.repo}#${run.subject.prNumber} ${run.subject.title} ${run.subject.authorLogin} ${run.subject.headRef}`.toLowerCase()
            if (include && terms.every((term) => text.includes(term))) items.push(queueItem(run, gate))
          }
        }
        const pressure = (i: QueueItemDto) => i.ageWorkingMinutes / Math.max(1, i.slaWorkingMinutes)
        items.sort((a, b) => pressure(b) - pressure(a))
        return { items, total: items.length }
      }),

    assignGate: (gateId, login) =>
      respond(() => {
        const { run, gate } = findGate(gateId)
        if (gate.status === 'Done') throw problem(409, 'This gate is already decided.')
        const author = run.subject.authorLogin
        let pick = login
        if (pick) {
          if (pick === author) throw problem(409, "Authors can't be assigned their own gate.")
        } else {
          const pool = teamMembers(gate.teamKey).filter((m) => m !== author && !passed(gate, m) && m !== gate.assigneeLogin)
          if (pool.length === 0) throw problem(409, `Nobody in ${gate.teamKey ?? 'the team'} is eligible: the author and everyone who passed are excluded.`)
          pick = pool[Math.min(pool.length - 1, Math.floor(random() * pool.length))]
        }
        gate.assigneeLogin = pick
        gate.assigneeDisplayName = personName(pick)
        gate.status = 'Assigned'
        touch(run)
        emit(run.id)
        return viewGate(run, gate)
      }),

    nudgeGate: (gateId) =>
      respond((): ReviewNudgeResultDto => {
        const { run, gate } = findGate(gateId)
        if (gate.status === 'Done') throw problem(409, 'This gate is already decided.')
        if (run.subject.authorLogin !== actor()) throw problem(409, "Only the PR's author nudges its reviewers.")
        const to = gate.assigneeLogin ? `@${gate.assigneeLogin}` : `@${gate.teamKey ?? 'the team'}`
        const at = isoNow()
        return { gateId, to, sentTo: [], at, nextAt: new Date(Date.parse(at) + 30 * 60_000).toISOString(), text: `Nudge to ${to}` }
      }),

    passGate: (gateId, reason) =>
      respond(() => {
        const { run, gate } = findGate(gateId)
        if (!reason?.trim()) throw problem(422, '"Not me" needs a reason.', { Reason: ['"Not me" needs a reason.'] })
        if (gate.status === 'Done') throw problem(409, 'This gate is already decided.')
        const who = actor()
        if (gate.assigneeLogin && gate.assigneeLogin !== who) throw problem(409, `This gate is assigned to ${gate.assigneeLogin}.`)
        gate.passes.push({ login: who, reason: reason.trim(), at: isoNow() })
        gate.assigneeLogin = null
        gate.assigneeDisplayName = null
        gate.status = 'Unassigned'
        touch(run)
        emit(run.id)
        return viewGate(run, gate)
      }),

    requestGateRound: async (runId, gateId, { steerPrompt }) => {
      const gate = openGateOf(requireRun(runId))
      if (gate?.id !== gateId || (gate.kind !== 'ReviewGate' && gate.kind !== 'ApprovalGate'))
        throw problem(409, 'The requested gate is missing or has changed.')
      return api.decideGate(gateId, { decision: 'AnotherRound', steerPrompt })
    },

    undoGate: (gateId) =>
      respond(() => {
        const { run, gate } = findGate(gateId)
        if (gate.decision !== 'Approve' || gate.undoneAt || run.status !== 'AwaitingMerge') throw problem(409, 'The pull request is already merged.')
        gate.undoneAt = isoNow()
        gate.undoneBy = actor()
        for (const node of run.nodes.filter((n) => n.status === 'Waiting')) node.status = 'Skipped'
        run.gates.push({ ...gate, id: `${gate.id}-again`, status: 'Assigned', openedAt: isoNow(), decision: null, decidedAt: null, decidedBy: null,
          undoneAt: null, undoneBy: null })
        run.nodes.push(exec(FAKE_GATE_NODE[gate.kind] ?? 'human-review', currentIteration(run), 'Waiting', { summary: 'waiting for a decision again' }))
        run.status = 'AtGate'
        run.stage = 'HumanGate'
        run.waitingOn = 'Humans'
        touch(run)
        emit(run.id)
        return viewRun(run)
      }),

    decideGate: (gateId, request: GateDecisionRequest) =>
      respond(() => {
        const { run, gate } = findGate(gateId)
        if (gate.status === 'Done') throw problem(409, 'This gate is already decided.')
        const who = actor()
        const refused = cannotDecide(run, gate, who)
        if (refused) throw problem(409, refused)
        if (!gate.allowedDecisions.includes(request.decision))
          throw problem(422, `${request.decision} is not allowed on this gate (allowed: ${gate.allowedDecisions.join(', ')}).`, { Decision: [`${request.decision} is not allowed on this gate.`] })
        const name = personName(who) ?? who
        gate.status = 'Done'
        gate.decision = request.decision
        gate.decidedAt = isoNow()
        gate.decidedBy = who
        if (!gate.assigneeLogin) {
          gate.assigneeLogin = who
          gate.assigneeDisplayName = personName(who)
        }
        gate.steerPrompt = request.decision === 'AnotherRound' ? request.steerPrompt?.trim() || null : null

        if (gate.kind === 'DisputedFindings') {
          // GitHub #336: a decision per listed finding, the request's decision for the rest, each recorded on the finding's reason.
          const listed = (gate.reasonDetails ?? []).filter((r) => r.kind === 'disputed-finding')
          const waiting = new Set(listed.filter((r) => !r.settled).map((r) => r.findingKey))
          for (const f of findingsOf(run.id).filter((x) => x.status === 'Disputed' && (listed.length === 0 || waiting.has(x.key)))) {
            const decision = request.findings?.[f.key] ?? request.decision
            f.status = decision === 'Approve' ? 'Dismissed' : decision === 'AnotherRound' ? 'Open' : f.status
            const outcome = decision === 'Approve' ? 'upheld' : decision === 'AnotherRound' ? 'kept' : 'closed'
            gate.reasonDetails = (gate.reasonDetails ?? []).map((r) =>
              r.kind === 'disputed-finding' && r.findingKey === f.key && !r.settled ? { ...r, settled: outcome, settledBy: gate.decidedBy, settledAt: gate.decidedAt } : r,
            )
          }
          touch(run)
          emit(run.id)
          return viewRun(run)
        }

        const gateNode = gateNodeOf(run)
        const verb = request.decision === 'AnotherRound' ? 'another-round' : request.decision.toLowerCase()
        if (gateNode) {
          complete(gateNode, `${name} → ${verb}${gate.steerPrompt ? ' with a steer' : ''}`)
          gateNode.outcome = verb
        }
        const it = currentIteration(run)
        if (request.decision === 'Approve') {
          run.nodes.push(exec('base-moved', it, 'Succeeded', { summary: 'unchanged', outcome: 'unchanged' }))
          run.nodes.push(exec('await-merge', it, 'Waiting', { summary: 'holding the approval until merge or close' }))
          run.status = 'AwaitingMerge'
          run.stage = 'BranchMaintenance'
          run.waitingOn = 'Author'
        } else if (request.decision === 'AnotherRound') {
          run.round += 1
          run.botOnlyRounds = 0
          run.status = 'Running'
          run.stage = 'Intake'
          run.waitingOn = 'Bot'
          startIteration(run, 'another-round')
        } else {
          run.status = 'Closed'
          run.stage = 'Done'
          run.waitingOn = null
        }
        touch(run)
        emit(run.id)
        return viewRun(run)
      }),

    getDefaultWorkflow: () => respond((): WorkflowGraphDto => DEFAULT_WORKFLOW),

    getWorkflowRevision: (revisionId) =>
      respond((): WorkflowGraphDto => {
        // every seeded run snapshotted the default workflow; saves add the others
        const saved = savedRevisions.find((revision) => revision.summary.id === revisionId)
        if (saved) return saved.graph
        if (revisionId !== DEFAULT_WORKFLOW.revisionId) throw problem(404, `No workflow revision ${revisionId}.`)
        return DEFAULT_WORKFLOW
      }),

    getWorkflowPolicy: (runId, revisionId) =>
      respond((): WorkflowPolicyDto => {
        const run = requireRun(runId)
        const selected = revisionId ?? run.workflowRevisionId
        if (selected && selected !== DEFAULT_WORKFLOW.revisionId) throw problem(404, 'No workflow revision ' + selected + '.')
        const { name, hash, nodes } = DEFAULT_WORKFLOW
        return { runId, revisionId: selected, name, hash, nodes: nodes.map(fakeWorkflowNodePolicy) }
      }),

    validateWorkflow: (graph) => respond((): WorkflowValidationDto => validateWorkflowGraph(graph)),

    getWorkflowSteps: () => respond(() => FAKE_STEP_CATALOGUE),

    saveWorkflowRevision: ({ scope, repositoryKey, runId, name, note, graph }) =>
      respond((): WorkflowRevisionSummaryDto => {
        // GH-62 S4: a next-round save names its run; the run keeps it as pending until its next round starts.
        let nextRoundRun: ReviewRunDetailDto | null = null
        if (scope === 'NextRound') {
          if (!runId) throw problem(422, 'A next-round workflow names the run it is for.', { runId: ['Name the run.'] })
          nextRoundRun = requireRun(runId)
          if (nextRoundRun.status === 'Closed' || nextRoundRun.status === 'Merged' || nextRoundRun.status === 'SkippedBudget')
            throw problem(409, 'The run has finished; it has no next round.', undefined, 'review_run_finished')
        }
        const key = nextRoundRun ? nextRoundRun.subject.repositoryKey ?? null : repositoryKey?.trim() || null
        if (!nextRoundRun && (scope === 'Repository') !== (key !== null))
          throw problem(422, 'A repository workflow names its repository; an instance one names none.', { repositoryKey: ['Check the scope.'] })
        const trimmedName = name.trim()
        const trimmedNote = note.trim()
        if (!trimmedName || trimmedName.length > WORKFLOW_REVISION_NAME_MAX)
          throw problem(422, 'Name the workflow.', { name: [`A saved workflow needs a name of at most ${WORKFLOW_REVISION_NAME_MAX} characters.`] })
        if (!trimmedNote || trimmedNote.length > WORKFLOW_REVISION_NOTE_MAX)
          throw problem(422, 'Add a note.', { note: [`A saved workflow needs a note of at most ${WORKFLOW_REVISION_NOTE_MAX} characters.`] })
        const validation = validateWorkflowGraph(graph)
        if (!validation.valid) throw new ApiError(422, 'Unprocessable Entity', { error: 'workflow_invalid', validation })
        const id = nextId(ID_KIND.event)
        const hash = 'sha256:' + id.replace(/-/g, '').padEnd(64, '0')
        const summary: WorkflowRevisionSummaryDto = {
          id, hash, name: trimmedName, scope, repositoryKey: key, note: trimmedNote, authorLogin: actor(), createdAt: isoNow(),
        }
        savedRevisions.push({ summary, graph: { ...clone(graph), name: trimmedName, revisionId: id, hash } })
        if (nextRoundRun) {
          nextRoundRun.pendingWorkflowRevisionId = id
          emit(nextRoundRun.id)
        }
        return summary
      }),

    listWorkflowRevisions: (scope, repositoryKey, page, pageSize) =>
      respond((): ListResult<WorkflowRevisionSummaryDto> => {
        const matching = savedRevisions
          .filter(({ summary }) => summary.scope === scope && summary.repositoryKey === (repositoryKey || null))
          .map(({ summary }) => summary)
          .reverse()
        const size = Math.min(Math.max(pageSize, 1), 100)
        const start = (Math.max(page, 1) - 1) * size
        return { items: matching.slice(start, start + size), total: matching.length }
      }),

    getMe: () => respond(viewer),

    getIdentities: () => respond(() => ({ identity: actor(), canEdit: false as const, items: [] })),

    putIdentity: () => respond(() => ({ identity: actor(), canEdit: false as const, items: [] })),

    seedDemo: async () => {
      api.reset()
      return api.listRuns()
    },
  }

  return api
}
