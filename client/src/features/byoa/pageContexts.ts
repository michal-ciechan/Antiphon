import type { AgentSummaryDto } from '../../api/agents'
import { prMarkdown } from '../../shared/prLinks'
import type { BoardDetailDto, CardDto } from '../../api/boards'
import type { CardThreadDto } from '../../api/cardThread'
import type {
  NodeExecutionDto,
  QueueItemDto,
  ReviewFindingDto,
  ReviewGateDto,
  ReviewRunDetailDto,
  ReviewRunSummaryDto,
} from '../../api/reviewEngine'
import type { ReviewEvalScoreDto } from '../../api/reviewEvals'
import { openGate } from '../review/run/gateRules'
import { CHECK_ROUTE, checkPagePath } from '../review/checks/checkPaths'
import { TRANSCRIPT_ROUTE, transcriptPagePath } from '../review/transcriptLink'
import type { ByoaApiRoute, ByoaItem, ByoaPageContribution, ByoaSelectionContribution } from './byoaContext'

/**
 * GitHub #113: what each wired page contributes to the BYOA context. Pure functions of the page's own data, so the
 * schema stays the same everywhere and a test can pin it. Lists are capped so a big page cannot make an unbounded
 * prompt; the cap is said in `omitted`.
 */

export const BYOA_LIST_CAP = 50

function capped<T>(rows: T[], what: string, omitted: string[]): T[] {
  if (rows.length > BYOA_LIST_CAP) omitted.push(`Only the first ${BYOA_LIST_CAP} of ${rows.length} ${what} are listed.`)
  return rows.slice(0, BYOA_LIST_CAP)
}

function runFields(run: ReviewRunSummaryDto): ByoaItem['fields'] {
  return {
    repo: run.subject.repo,
    pr: run.subject.prNumber,
    title: run.subject.title,
    // GitHub #286: the pull request's link next to the reference.
    prUrl: run.subject.url ?? null,
    author: run.subject.authorLogin,
    status: run.status,
    stage: run.stage,
    round: run.round,
    waitingOn: run.waitingOn,
    openGate: run.openGate ? `${run.openGate.title} (${run.openGate.kind}, gate ${run.openGate.id})` : null,
    openFindings: run.openFindings,
    openBlockers: run.openBlockers,
    dryRun: run.dryRun ?? false,
    costUsd: Number(run.costUsd.toFixed(4)),
    updatedAt: run.updatedAt,
  }
}

function runItem(run: ReviewRunSummaryDto): ByoaItem {
  return { kind: 'run', id: run.id, label: `${prMarkdown(run.subject.repo, run.subject.prNumber, run.subject.url)}: ${run.subject.title}`, fields: runFields(run), link: `/reviews/${run.id}` }
}

function runRoutes(runId: string): ByoaApiRoute[] {
  return [
    { method: 'GET', path: `/api/review-runs/${runId}`, description: 'the run: gates, iterations, node executions', scope: 'reviews.read' },
    { method: 'GET', path: `/api/review-runs/${runId}/findings`, description: 'the findings', scope: 'reviews.read' },
    { method: 'GET', path: `/api/review-runs/${runId}/findings/dropped`, description: 'candidates dropped by collate or the verifier, and why', scope: 'reviews.read' },
    // GitHub #167: everything the run kept, for analysing it.
    {
      method: 'GET',
      path: `/api/review-runs/${runId}/findings/export`,
      description: 'findings for scoring: posted, not posted and dropped, each with placement, placementReason and roundBar',
      scope: 'reviews.read',
    },
    {
      method: 'GET',
      path: `/api/review-runs/${runId}/trace?format=otlp&sessions=true&content=true`,
      description: 'the run as one trace (format=otlp|jsonl; sessions=true adds reviewer transcripts, content=true their redacted text)',
      scope: 'reviews.read',
    },
    { method: 'GET', path: `/api/review-runs/${runId}/artifacts.zip`, description: "the run's artifacts as one zip; execution=<id> or node=<step> (repeatable), iteration, item pick executions, include=inputs,outputs,transcripts,trace,decisions picks parts; manifest.json lists what was not retained", scope: 'reviews.read' },
    { method: 'GET', path: `/api/byoa/activity?reviewRunId=${runId}`, description: 'what agents did on this run with BYOA keys', scope: 'reviews.read' },
    // GitHub #178: the effective configuration the run used, a preview of what a run would get now, and a diff of two.
    {
      method: 'GET',
      path: `/api/review-runs/${runId}/config`,
      description: 'the effective configuration the run used: checks, prompts, workflow, models and policy, each value with the layer (and commit) that set it, lock states and hashes',
      scope: 'reviews.read',
    },
    { method: 'POST', path: '/api/review-config/preview', description: 'the configuration a run of a repo would get now (repo, baseSha, changedPaths, team, facets, candidate bundles)', scope: 'reviews.read' },
    { method: 'POST', path: '/api/review-config/diff', description: 'what differs between two runs or previews ({ left: { runId }, right: { preview } })', scope: 'reviews.read' },
    // GitHub #181: every node's final prompt down to the text sent, labelled by source; a preview, a diff, and change by prompt.
    {
      method: 'GET',
      path: `/api/review-runs/${runId}/prompts`,
      description: "each node's final prompt as sent (system, shared prefix, group tail, user message), every section with its source layer, file, commit, tokens and cache breakpoints, and the run's change requests",
      scope: 'reviews.read',
    },
    { method: 'POST', path: '/api/review-config/prompts', description: `the final prompts a run would send now ({ preview: { repo, prNumber }, runId: "${runId}" })`, scope: 'reviews.read' },
    { method: 'POST', path: '/api/review-config/prompts/diff', description: `the final prompts of this run against the repo now ({ left: { runId }, right: { preview, groupsFromRun } })`, scope: 'reviews.read' },
    {
      method: 'POST',
      path: '/api/review-prompt-changes',
      description: `ask for a prompt change in words ({ runId: "${runId}", target, anchor, request }): the agent's anchored patch, its layer and the final prompt diff, or refused by a guard`,
      scope: 'reviews.write',
    },
    { method: 'POST', path: '/api/review-prompt-changes/{id}/confirm', description: 'open the proposed prompt change as a pull request (optionally { evalSuite })', scope: 'reviews.write' },
    { method: 'POST', path: `/api/review-runs/${runId}/publish-dry-run`, description: 'publish a dry run: posts its recorded review to the code host (approve=true also approves and needs reviews.approve)', scope: 'reviews.write' },
    { method: 'POST', path: '/api/review-runs', description: 'start a review; send "dryRun": true for a dry run', scope: 'reviews.dryrun' },
    // GitHub #145 item 3.
    {
      method: 'POST',
      path: `/api/review-runs/${runId}/promote-dry-run`,
      description: 'promote a dry run to a live run: posts what it recorded and continues from where it stopped (approve=true posts its approval and needs reviews.approve)',
      scope: 'reviews.write',
    },
  ]
}

function gateItem(gate: ReviewGateDto): ByoaItem {
  return {
    kind: 'gate',
    id: gate.id,
    label: `${gate.kind} (${gate.status})`,
    fields: {
      kind: gate.kind,
      status: gate.status,
      assignee: gate.assigneeLogin,
      team: gate.teamKey,
      openedAt: gate.openedAt,
      reasons: gate.reasons,
      allowedDecisions: gate.allowedDecisions,
      viewerCanDecide: gate.viewerCanDecide,
      viewerCannotDecideReason: gate.viewerCannotDecideReason,
    },
  }
}

/** `/reviews/:runId`: the run, its open gate and counts; the findings as visible items. */
export function reviewRunContribution(run: ReviewRunDetailDto, findings: ReviewFindingDto[], tab: string, errors: string[]): ByoaPageContribution {
  const omitted: string[] = []
  const gate = openGate(run) ?? null
  const counts: Record<string, number> = {}
  for (const f of findings) counts[f.status] = (counts[f.status] ?? 0) + 1
  return {
    area: 'reviews',
    title: `Review run: ${prMarkdown(run.subject.repo, run.subject.prNumber, run.subject.url)}`,
    route: '/reviews/:runId',
    guide: 'reviews',
    tab,
    ids: {
      runId: run.id,
      subjectId: run.subject.id,
      baseSha: run.subject.baseSha,
      headSha: run.subject.headSha,
      ...(run.workflowRevisionId ? { workflowRevisionId: run.workflowRevisionId } : {}),
      ...(gate ? { openGateId: gate.id } : {}),
    },
    visible: {
      ...runFields(run),
      prUrl: run.subject.url,
      baseRef: run.subject.baseRef,
      headRef: run.subject.headRef,
      categories: run.categories,
      blastRadius: run.blastRadius
        ? Object.entries(run.blastRadius).map(([k, v]) => `${k}=${v}`)
        : null,
      models: run.models,
      iterations: run.iterations.length,
      findingsByStatus: Object.entries(counts).map(([k, v]) => `${k}=${v}`),
      dryRunWrites: run.dryRunWrites?.length ?? 0,
    },
    errors,
    selection: gate ? [gateItem(gate)] : [],
    items: capped(findings, 'findings', omitted).map((f) => findingItem(f, run.id)),
    links: [
      { label: 'This run', href: `/reviews/${run.id}` },
      { label: 'Workflow tab', href: `/reviews/${run.id}?tab=workflow` },
      { label: 'Timeline tab', href: `/reviews/${run.id}?tab=timeline` },
      { label: 'Trace tab', href: `/reviews/${run.id}?tab=trace` },
      { label: 'Effective config tab', href: `/reviews/${run.id}?tab=config` },
      ...(run.subject.url ? [{ label: 'Pull request', href: run.subject.url }] : []),
    ],
    apiRoutes: [
      ...runRoutes(run.id),
      ...(gate
        ? [{ method: 'POST' as const, path: `/api/review-gates/${gate.id}/decision`, description: 'decide the open gate (only when the person asks)', scope: 'reviews.approve' }]
        : []),
    ],
    omitted: [
      ...omitted,
      'Workflow node definitions and execution outputs are not listed; select a node on the Workflow tab, or fetch GET /api/review-runs/{id} for the execution ids and GET /api/review-runs/{id}/executions/{executionId}/output for one output.',
    ],
  }
}

export function findingItem(f: ReviewFindingDto, runId: string): ByoaItem {
  return {
    kind: 'finding',
    id: f.id,
    label: `${f.key} ${f.severity}: ${f.title}`,
    fields: {
      key: f.key,
      severity: f.severity,
      status: f.status,
      location: `${f.filePath}${f.lineStart ? `:${f.lineStart}${f.lineEnd && f.lineEnd !== f.lineStart ? `-${f.lineEnd}` : ''}` : ''}`,
      checkId: f.checkId,
      confidence: f.confidence,
      flags: f.flags,
      roundRaised: f.roundRaised,
      posted: f.posted,
      syncState: f.syncState,
      lastResponse: f.events.length ? `${f.events[f.events.length - 1].action} by ${f.events[f.events.length - 1].actorLogin}` : null,
    },
    body: [f.body, f.suggestion ? `Suggestion: ${f.suggestion}` : null, f.checkWhy ? `Why the check exists: ${f.checkWhy}` : null].filter(Boolean).join('\n\n'),
    diff: f.hunk,
    link: `/reviews/${runId}?finding=${encodeURIComponent(f.key)}`,
  }
}

/** The Findings tab's selected finding. */
export function findingSelection(f: ReviewFindingDto, runId: string): ByoaSelectionContribution {
  return {
    items: [findingItem(f, runId)],
    apiRoutes: [
      { method: 'POST', path: `/api/review-findings/${f.id}/responses`, description: `respond to ${f.key} (WillFix, Fixed, Dismiss, Dispute, Question, Defer, NotABlocker, Reply)`, scope: 'reviews.write' },
    ],
  }
}

/** The Workflow tab's selected node and its executions (the latest one in full). */
export function workflowNodeSelection(runId: string, stepId: string, item: string | null, execs: NodeExecutionDto[]): ByoaSelectionContribution {
  const latest = execs[execs.length - 1]
  const items: ByoaItem[] = [
    {
      kind: 'workflow-node',
      id: item ? `${stepId}::${item}` : stepId,
      label: item ? `${stepId} · ${item}` : stepId,
      fields: { stepId, item, executions: execs.length },
      link: `/reviews/${runId}?tab=workflow`,
    },
  ]
  if (latest) items.push(executionItem(latest, runId))
  // GitHub #172: a context-plan execution's ledger: what the shared reviewer pack holds of each file, why, and which rule chose it.
  if (latest?.contextPlan) items.push(...contextPlanItems(latest.contextPlan))
  return { items, apiRoutes: latest ? executionRoutes(runId, latest) : [] }
}

/** GitHub #172: one item per plan ledger row (capped), each with its decision, reason, tokens and the rule or model that chose it. */
export function contextPlanItems(plan: NonNullable<NodeExecutionDto['contextPlan']>): ByoaItem[] {
  return plan.planLedger.slice(0, BYOA_LIST_CAP).map((e) => ({
    kind: 'context-plan-file',
    id: e.path,
    label: `${e.decision.toLowerCase()} ${e.path}`,
    fields: { decision: e.decision.toLowerCase(), class: e.class, role: e.role, tokens: e.tokens, by: e.by, planMode: plan.mode },
    body: e.reason,
  }))
}

/**
 * GitHub #167: the routes that read one execution: its summary, structured output, transcripts, raw artifacts and trace, and
 * (GitHub #136) why it hit or missed the model-call cache when the cache was in play.
 */
export function executionRoutes(runId: string, latest: NodeExecutionDto): ByoaApiRoute[] {
  const base = `/api/review-runs/${runId}/executions/${latest.id}`
  const apiRoutes: ByoaApiRoute[] = [
    { method: 'GET', path: `${base}/summary`, description: 'the whole execution summary, paged', scope: 'reviews.read' },
    {
      method: 'GET',
      path: `${base}/output`,
      description: 'the stored output (collate candidates, verify kept and dropped, publish placement), redacted and capped',
      scope: 'reviews.read',
    },
    { method: 'GET', path: `${base}/transcripts`, description: 'the retained transcripts by part and attempt (then /transcripts/{part}?attempt=N&offset=0)', scope: 'reviews.read' },
    { method: 'GET', path: `${base}/artifacts`, description: 'the raw parts: pack, model-call input and output per attempt (then /artifacts/{part}?attempt=N)', scope: 'reviews.read' },
    // GitHub #171: one record per model call, and each call's exact request and raw response.
    {
      method: 'GET',
      path: `${base}/calls`,
      description:
        "the model-call records, one per call: call id (the span's antiphon.call.id and the proxy's x-litellm-call-id), usage split, cost, provider call id, outcome and HTTP status, with each call's requestUrl and responseUrl (then /calls/{callId})",
      scope: 'reviews.read',
    },
    { method: 'GET', path: `${base}/trace?content=true`, description: "this execution's attempts and transcripts as a trace (format, attempt, part, content)", scope: 'reviews.read' },
  ]
  // GitHub #136: why the latest execution hit or missed the model-call cache.
  if (latest.cacheStatus)
    apiRoutes.push({
      method: 'GET',
      path: `/api/review-runs/${runId}/nodes/${latest.id}/cache`,
      description: "why this execution hit or missed the model-call cache: key manifest, nearest earlier entries, a hit's origin",
      scope: 'reviews.read',
    })
  return apiRoutes
}

/** GitHub #118/#136: the cache status and its one-line reason, only when the model-call cache was in play. */
function cacheFields(e: NodeExecutionDto): ByoaItem['fields'] {
  if (!e.cacheStatus) return {}
  return {
    cacheStatus: e.cacheStatus,
    cacheReason: e.cacheReason ?? null,
    cacheSavedUsd: Number((e.cacheSavedUsd ?? 0).toFixed(4)),
  }
}

/** One execution; its link is its full-width transcript page (GitHub #199), a URL an agent can hand a person. */
function executionItem(e: NodeExecutionDto, runId: string): ByoaItem {
  return {
    kind: 'execution',
    id: e.id,
    label: `${e.nodeId}${e.itemKey ? ` · ${e.itemKey}` : ''} (iteration ${e.iteration})`,
    link: transcriptPagePath(runId, e.id),
    fields: {
      kind: e.kind,
      status: e.status,
      outcome: e.outcome,
      provider: e.provider,
      model: e.model,
      transport: e.transport,
      costUsd: Number(e.costUsd.toFixed(4)),
      inputTokens: e.inputTokens,
      outputTokens: e.outputTokens,
      startedAt: e.startedAt,
      completedAt: e.completedAt,
      warnings: e.warnings ?? [],
      ...cacheFields(e),
      ...(e.contextPlan
        ? {
            contextPlanMode: e.contextPlan.mode,
            contextPlanFiles: e.contextPlan.planLedger.length,
            contextPlanSharedTokens: e.contextPlan.sharedTokens,
            contextPlanBudgetTokens: e.contextPlan.budgetTokens,
            // GitHub #172 follow-up: the groups the budget was sized for and the shared section over them (extra tokens per run).
            ...(e.contextPlan.budget
              ? {
                  contextPlanGroups: e.contextPlan.budget.groups,
                  contextPlanExtraTokens: e.contextPlan.sharedTokens * e.contextPlan.budget.groups,
                }
              : {}),
          }
        : {}),
    },
    body: e.summary,
  }
}

/**
 * GitHub #202: `/review-checks/:checkId?run=`: one check's page (definition, source, full text, recent runs, rates; a run's context),
 * and the route that reads the same view.
 */
export function reviewCheckContribution(input: { checkId: string; runId: string | null; errors: string[] }): ByoaPageContribution {
  const { checkId, runId, errors } = input
  return {
    area: 'reviews',
    title: 'Review check',
    route: CHECK_ROUTE,
    guide: 'reviews',
    ids: runId ? { checkId, runId } : { checkId },
    errors,
    links: [{ label: 'This check', href: checkPagePath(checkId, runId) }, ...(runId ? [{ label: 'The run', href: `/reviews/${runId}` }] : [])],
    apiRoutes: [
      {
        method: 'GET',
        path: `/api/review-checks/${encodeURIComponent(checkId)}${runId ? `?runId=${encodeURIComponent(runId)}` : ''}`,
        description: 'the check: definition, source layer, full text, recent runs and rates, and with runId why that run selected it and its result',
        scope: 'reviews.read',
      },
    ],
  }
}

/**
 * GitHub #199: `/reviews/:runId/executions/:executionId/transcript`: one execution's transcript full width. The page's
 * attempt and content state, the execution, and the trace route that reads the same view (with content).
 */
export function executionTranscriptContribution(input: {
  runId: string
  executionId: string
  execution: NodeExecutionDto | null
  attempt: number | null
  content: boolean
  errors: string[]
}): ByoaPageContribution {
  const { runId, executionId, execution, attempt, content, errors } = input
  const query = new URLSearchParams()
  if (attempt) query.set('attempt', String(attempt))
  query.set('content', 'true')
  return {
    area: 'reviews',
    title: 'Execution transcript',
    route: TRANSCRIPT_ROUTE,
    guide: 'reviews',
    ids: { runId, executionId },
    visible: { attempt: attempt ?? 'all', content },
    errors,
    selection: execution ? [executionItem(execution, runId)] : [],
    links: [
      { label: 'This transcript', href: transcriptPagePath(runId, executionId, { attempt, content }) },
      { label: 'The run', href: `/reviews/${runId}?tab=workflow` },
    ],
    apiRoutes: [
      {
        method: 'GET',
        path: `/api/review-runs/${runId}/executions/${executionId}/trace?${query}`,
        description: "this execution's attempts and transcripts as a trace, as the page shows it, with content",
        scope: 'reviews.read',
      },
      { method: 'GET', path: `/api/review-runs/${runId}`, description: 'the run: gates, iterations, node executions', scope: 'reviews.read' },
    ],
    omitted: ['Span content is left out: read the trace route with content=true.'],
  }
}

/**
 * GitHub #167: `/reviews/evals/:evalId`: the eval's score, each case's run, and the routes for its score, trace diff (against
 * the baseline when one is set) and artifact bundle. Each case run is an ordinary review run, read with the reviews routes.
 */
export function reviewEvalContribution(evalId: string, baseline: string | null, score: ReviewEvalScoreDto | null, errors: string[]): ByoaPageContribution {
  const omitted: string[] = []
  const evals = `/api/review-evals/runs/${encodeURIComponent(evalId)}`
  const base = baseline ? encodeURIComponent(baseline) : null
  return {
    area: 'experiments',
    title: `Eval ${evalId}${score ? `: ${score.suite}` : ''}`,
    route: '/reviews/evals/:evalId',
    guide: 'experiments',
    ids: { evalId, ...(baseline ? { baselineEvalId: baseline } : {}) },
    visible: score
      ? {
          suite: score.suite,
          passed: score.passed,
          failed: score.failed,
          pending: score.pending,
          recall: score.recall,
          noise: score.noise,
          costUsd: Number(score.costUsd.toFixed(4)),
          placementAccuracy: score.placementAccuracy ?? null,
          // GitHub #172: reviewer reads (on files the pack held, and on files it did not), plan quality and pack tokens.
          ...(score.context
            ? {
                reads: score.context.reads,
                heldReads: score.context.heldReads,
                missedReads: score.context.missedReads,
                planSkipShare: score.context.planSkipShare,
                firstRequestTokens: score.context.firstRequestTokens,
              }
            : {}),
        }
      : {},
    errors,
    items: capped(score?.cases ?? [], 'cases', omitted).map((c) => ({
      kind: 'eval-case',
      id: c.case,
      label: c.case,
      fields: {
        runId: c.runId,
        state: c.state,
        passed: c.passed,
        recall: c.recall,
        noise: c.noise,
        costUsd: Number(c.costUsd.toFixed(4)),
        failedChecks: c.checks.filter((k) => !k.passed).map((k) => k.expectation),
      },
      link: c.runId ? `/reviews/${c.runId}` : null,
    })),
    links: [
      { label: 'This eval', href: `/reviews/evals/${encodeURIComponent(evalId)}${base ? `?baseline=${base}` : ''}` },
      { label: 'Evals', href: '/reviews/evals' },
    ],
    apiRoutes: [
      { method: 'GET', path: `${evals}${base ? `?baseline=${base}` : ''}`, description: 'the score: each case and expectation, recall, noise, cost (baseline adds regressions and improvements)', scope: 'experiments.read' },
      {
        method: 'GET',
        path: `${evals}/trace-diff?baseline=${base ?? '{baselineEvalId}'}`,
        description: "each case's run against the baseline eval's run, node by node",
        scope: 'experiments.read',
      },
      { method: 'GET', path: `${evals}/artifacts`, description: "the eval's artifact bundle: each case's captured state", scope: 'experiments.read' },
      { method: 'POST', path: '/api/review-evals/replay', description: 'grade an artifact bundle against the current suite (no model call, nothing stored)', scope: 'experiments.read' },
      { method: 'GET', path: `/api/review-runs?eval=${encodeURIComponent(evalId)}`, description: "this eval's case runs; read each with the reviews routes (trace, findings, executions)", scope: 'reviews.read' },
    ],
    omitted: [...omitted, 'Case runs are listed by id only; open a run, or fetch its trace and findings with the reviews routes.'],
  }
}

/** `/reviews`: filters and the visible runs. */
export function reviewRunsContribution(input: {
  filters: Record<string, string | boolean | string[] | null>
  rows: ReviewRunSummaryDto[]
  total: number
  showFinished: boolean
  view: string
  errors: string[]
}): ByoaPageContribution {
  const omitted: string[] = []
  return {
    area: 'reviews',
    title: 'Review runs',
    route: '/reviews',
    guide: 'reviews',
    tab: input.view,
    filters: { ...input.filters, showFinished: input.showFinished },
    sort: { by: 'updatedAt', direction: 'desc' },
    visible: {
      shown: input.rows.length,
      total: input.total,
      atGate: input.rows.filter((r) => r.status === 'AtGate').length,
    },
    errors: input.errors,
    items: capped(input.rows, 'runs', omitted).map(runItem),
    links: [{ label: 'Runs list', href: '/reviews' }],
    apiRoutes: [
      { method: 'GET', path: '/api/review-runs?active=true', description: 'the runs (filters: status, repo, stage, q, gate, active)', scope: 'reviews.read' },
      { method: 'GET', path: '/api/review-runs/kpis', description: 'the KPIs', scope: 'reviews.read' },
      // GitHub #145 item 2.
      {
        method: 'POST',
        path: '/api/review-runs/publish-dry-runs?preview=true',
        description: 'which unposted dry runs would be published (filters: repo, maxAgeDays, outcome=clean|findings); posts nothing',
        scope: 'reviews.read',
      },
      {
        method: 'POST',
        path: '/api/review-runs/publish-dry-runs',
        description: 'publish every unposted dry run whose PR is open and still at the recorded head; approve=true also posts approvals (reviews.approve)',
        scope: 'reviews.write',
      },
    ],
    omitted,
  }
}

/** `/review-queue`: the scope tab, gate-kind filter and the visible queue items. */
export function reviewQueueContribution(input: {
  scope: string
  kinds: string[]
  viewerLogin: string
  rows: QueueItemDto[]
  counts: Record<string, number | undefined>
  errors: string[]
}): ByoaPageContribution {
  const omitted: string[] = []
  return {
    area: 'review-queue',
    title: 'Review queue',
    route: '/review-queue',
    guide: 'reviews',
    tab: input.scope,
    filters: { gateKinds: input.kinds },
    sort: { by: 'slaPressure', direction: 'desc' },
    ids: { viewerLogin: input.viewerLogin },
    visible: Object.fromEntries(Object.entries(input.counts).map(([k, v]) => [`count${k}`, v ?? null])),
    errors: input.errors,
    items: capped(input.rows, 'queue items', omitted).map((q) => ({
      kind: 'queue-item',
      id: q.gate.id,
      label: `${q.gate.kind} on ${prMarkdown(q.run.subject.repo, q.run.subject.prNumber, q.run.subject.url)}`,
      fields: {
        runId: q.run.id,
        gateKind: q.gate.kind,
        gateStatus: q.gate.status,
        assignee: q.gate.assigneeLogin,
        team: q.gate.teamKey,
        ageWorkingMinutes: q.ageWorkingMinutes,
        slaState: q.slaState,
        viewerCanDecide: q.gate.viewerCanDecide,
      },
      link: `/reviews/${q.run.id}`,
    })),
    links: [{ label: 'Review queue', href: '/review-queue' }],
    apiRoutes: [
      { method: 'GET', path: `/api/review-queue?scope=${input.scope}`, description: 'the queue for this tab', scope: 'reviews.read' },
      { method: 'POST', path: '/api/review-gates/{gateId}/assign', description: 'take a gate', scope: 'reviews.write' },
      { method: 'POST', path: '/api/review-gates/{gateId}/decision', description: 'decide a gate (only when the person asks)', scope: 'reviews.approve' },
    ],
    omitted,
  }
}

function cardItem(card: CardDto): ByoaItem {
  return {
    kind: 'card',
    id: card.id,
    label: `${card.identifier}: ${card.title}`,
    fields: {
      identifier: card.identifier,
      boardId: card.boardId,
      status: card.status,
      importance: card.importance,
      urgency: card.urgency,
      labels: card.labels,
      assignedAgent: card.assignedAgentName,
      workflowStage: card.currentWorkflowStageName,
      updatedAt: card.updatedAt,
    },
    body: card.description,
    link: `/boards/${card.boardId}?card=${card.id}`,
  }
}

/** `/boards` and `/boards/:id`: the board, its columns' counts, and the selected card. */
export function boardContribution(board: BoardDetailDto | null, selected: CardDto | null, showArchived: boolean): ByoaPageContribution {
  const omitted: string[] = ['Cards are summarised by column; open a card (or fetch GET /api/cards/{id}) for its full text.']
  return {
    area: 'boards',
    title: board ? `Board: ${board.projectName} / ${board.name}` : 'Boards',
    route: board ? '/boards/:id' : '/boards',
    guide: 'cards-and-agents',
    filters: { archived: showArchived },
    ids: { ...(board ? { boardId: board.id, projectId: board.projectId } : {}), ...(selected ? { cardId: selected.id } : {}) },
    visible: board ? Object.fromEntries(board.columns.map((c) => [c.name, c.cards.length])) : {},
    selection: selected ? [cardItem(selected)] : [],
    links: board ? [{ label: 'This board', href: `/boards/${board.id}` }] : [{ label: 'Boards', href: '/boards' }],
    apiRoutes: [
      ...(board ? [{ method: 'GET' as const, path: `/api/boards/${board.id}`, description: 'the board with its columns and cards', scope: 'cards.read' }] : []),
      ...(selected
        ? [
            { method: 'GET' as const, path: `/api/cards/${selected.id}`, description: 'the selected card', scope: 'cards.read' },
            { method: 'GET' as const, path: `/api/cards/${selected.id}/thread`, description: "the card's thread", scope: 'cards.read' },
          ]
        : []),
    ],
    omitted: board ? omitted : ['The all-boards overview lists no cards; open a board.'],
  }
}

/** `/thread/:cardId`: the card and its thread's tasks. */
export function cardThreadContribution(identifier: string, thread: CardThreadDto | null): ByoaPageContribution {
  return {
    area: 'cards',
    title: thread ? `Card ${thread.identifier}: ${thread.card.title}` : `Card ${identifier}`,
    route: '/thread/:cardId',
    guide: 'cards-and-agents',
    ids: { card: identifier, ...(thread ? { cardId: thread.card.id, boardId: thread.card.boardId } : {}) },
    visible: thread ? { status: thread.card.status, tasks: thread.tasks.length, plans: thread.plans.length, commits: thread.commits.length } : {},
    selection: thread ? [cardItem(thread.card)] : [],
    items: (thread?.tasks ?? []).slice(0, BYOA_LIST_CAP).map((t) => ({
      kind: 'agent-task',
      id: t.id,
      label: t.title,
      fields: { status: t.status, kind: t.kind, agentKind: t.agentKind, modelLevel: t.modelLevel, agent: t.agentName, createdAt: t.createdAt },
    })),
    links: [{ label: 'This thread', href: `/thread/${encodeURIComponent(identifier)}` }],
    apiRoutes: [
      { method: 'GET', path: `/api/cards/${encodeURIComponent(identifier)}`, description: 'the card', scope: 'cards.read' },
      { method: 'GET', path: `/api/cards/${encodeURIComponent(identifier)}/thread`, description: 'the thread: plans, tasks, commits', scope: 'cards.read' },
      { method: 'POST', path: `/api/cards/${encodeURIComponent(identifier)}/comments`, description: 'comment on the card', scope: 'cards.write' },
    ],
    omitted: ['Plan bodies and commit diffs are not included; fetch the thread.'],
  }
}

/** `/agents`: the agent list and the selected agent. */
export function agentsContribution(agents: AgentSummaryDto[], selected: AgentSummaryDto | null): ByoaPageContribution {
  const omitted: string[] = ['Live terminal output is not included; fetch the session transcript.']
  return {
    area: 'agents',
    title: selected ? `Agents: ${selected.name}` : 'Agents',
    route: '/agents',
    guide: 'cards-and-agents',
    ids: selected ? { agentId: selected.id, ...(selected.liveSession ? { sessionId: selected.liveSession.id } : {}) } : {},
    visible: { agents: agents.length, running: agents.filter((a) => a.liveSession).length },
    selection: selected
      ? [
          {
            kind: 'agent',
            id: selected.id,
            label: selected.name,
            fields: {
              status: selected.status,
              board: selected.boardName,
              currentCardId: selected.currentCardId,
              queueLength: selected.queueLength,
              alwaysOn: selected.alwaysOn,
              liveSessionId: selected.liveSession?.id ?? null,
            },
            body: selected.details,
            link: `/agents?agent=${selected.id}`,
          },
        ]
      : [],
    items: capped(agents, 'agents', omitted).map((a) => ({
      kind: 'agent',
      id: a.id,
      label: a.name,
      fields: { status: a.status, board: a.boardName, queueLength: a.queueLength },
      link: `/agents?agent=${a.id}`,
    })),
    links: [{ label: 'Agents', href: '/agents' }],
    apiRoutes: [
      { method: 'GET', path: '/api/agents', description: 'every agent', scope: 'agents.read' },
      ...(selected
        ? [
            { method: 'GET' as const, path: `/api/agents/${selected.id}`, description: 'the selected agent', scope: 'agents.read' },
            ...(selected.liveSession
              ? [{ method: 'GET' as const, path: `/api/sessions/${selected.liveSession.id}/transcript`, description: "the live session's transcript", scope: 'agents.read' }]
              : []),
          ]
        : []),
    ],
    omitted,
  }
}

/** GitHub #133: `/agents/:id/files`, the full-screen files review: the agent, its session and the open file. */
export function agentFilesContribution(
  agentId: string,
  agent: AgentSummaryDto | null,
  selectedPath: string | null,
  view: string | null,
): ByoaPageContribution {
  const files = `/api/agents/${agentId}/files`
  const sessionId = agent?.liveSession?.id ?? null
  return {
    area: 'agents',
    title: agent ? `Agent files: ${agent.name}` : 'Agent files',
    route: '/agents/:id/files',
    guide: 'cards-and-agents',
    ids: { agentId, ...(sessionId ? { sessionId } : {}) },
    ...(selectedPath ? { filters: { file: selectedPath, ...(view ? { view } : {}) } } : {}),
    visible: agent ? { status: agent.status, board: agent.boardName, workingDirectory: agent.workingDirectory } : {},
    selection: selectedPath
      ? [
          {
            kind: 'file',
            id: selectedPath,
            label: selectedPath,
            fields: { agentId, view: view ?? 'default' },
            link: `/agents/${agentId}/files?file=${encodeURIComponent(selectedPath)}`,
          },
        ]
      : [],
    links: [
      { label: 'Agent files', href: `/agents/${agentId}/files` },
      { label: 'Agents', href: `/agents?agent=${agentId}` },
    ],
    apiRoutes: [
      { method: 'GET', path: `/api/agents/${agentId}`, description: 'the agent', scope: 'agents.read' },
      { method: 'GET', path: `${files}?since=checkpoint`, description: 'the files the agent changed since its checkpoint', scope: 'agents.read' },
      { method: 'GET', path: `${files}/tree`, description: "the agent's workspace tree", scope: 'agents.read' },
      ...(selectedPath
        ? [
            {
              method: 'GET' as const,
              path: `${files}/content?path=${encodeURIComponent(selectedPath)}&rev=work&since=checkpoint`,
              description: 'the open file (rev=head for the committed copy)',
              scope: 'agents.read',
            },
          ]
        : []),
      ...(sessionId
        ? [{ method: 'GET' as const, path: `/api/sessions/${sessionId}/transcript`, description: "the live session's transcript", scope: 'agents.read' }]
        : []),
    ],
    omitted: ['File contents and diffs are not included; fetch the open file.', 'Live terminal output is not included; fetch the session transcript.'],
  }
}
