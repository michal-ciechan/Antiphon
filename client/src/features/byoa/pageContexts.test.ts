import { describe, expect, it } from 'vitest'
import type { AgentSummaryDto } from '../../api/agents'
import type { NodeExecutionDto } from '../../api/reviewEngine'
import type { ReviewEvalScoreDto } from '../../api/reviewEvals'
import { agentFilesContribution, executionTranscriptContribution, reviewEvalContribution, workflowNodeSelection } from './pageContexts'

/**
 * GitHub #133: the full-screen agent files page (`/agents/:id/files`) has no app header, so it carries its own BYOA
 * button and describes itself: the agent, the open file and the routes to fetch the files.
 */
const AGENT = {
  id: 'agent-1',
  name: 'Builder',
  status: 'Running',
  boardName: 'Main',
  workingDirectory: 'C:\\work\\builder',
  liveSession: { id: 'session-9' },
} as unknown as AgentSummaryDto

describe('agentFilesContribution', () => {
  it('names the agent, its session and the open file, with the routes to fetch it', () => {
    const page = agentFilesContribution('agent-1', AGENT, 'src/app.ts', 'raw')

    expect(page.route).toBe('/agents/:id/files')
    expect(page.area).toBe('agents')
    expect(page.guide).toBe('cards-and-agents')
    expect(page.title).toBe('Agent files: Builder')
    expect(page.ids).toEqual({ agentId: 'agent-1', sessionId: 'session-9' })
    expect(page.filters).toEqual({ file: 'src/app.ts', view: 'raw' })
    expect(page.selection).toEqual([
      expect.objectContaining({ kind: 'file', id: 'src/app.ts', link: '/agents/agent-1/files?file=src%2Fapp.ts' }),
    ])
    const paths = (page.apiRoutes ?? []).map((r) => r.path)
    expect(paths).toContain('/api/agents/agent-1/files/content?path=src%2Fapp.ts&rev=work&since=checkpoint')
    expect(paths).toContain('/api/sessions/session-9/transcript')
    expect((page.apiRoutes ?? []).every((r) => r.method === 'GET' && r.scope === 'agents.read')).toBe(true)
  })

  it('has no selection or file route while no file is open and the agent is still loading', () => {
    const page = agentFilesContribution('agent-1', null, null, null)

    expect(page.title).toBe('Agent files')
    expect(page.ids).toEqual({ agentId: 'agent-1' })
    expect(page.filters).toBeUndefined()
    expect(page.selection).toEqual([])
    expect((page.apiRoutes ?? []).some((r) => r.path.includes('/files/content'))).toBe(false)
  })
})

/**
 * GitHub #136: the Workflow tab's node selection tells an agent the latest execution's model-call cache status and the
 * reason it kept, with the route that explains it in full; an execution the cache never saw adds neither.
 */
describe('workflowNodeSelection model-call cache', () => {
  function exec(overrides: Partial<NodeExecutionDto>): NodeExecutionDto {
    return {
      id: 'exec-1', nodeId: 'categorise', iteration: 1, kind: 'Decision', status: 'Succeeded', itemKey: null, outcome: 'feature',
      provider: 'jev', model: 'm1', transport: 'Http', inputTokens: 10, outputTokens: 2, costUsd: 0, startedAt: null, completedAt: null,
      summary: 'categorised', ...overrides,
    }
  }

  it('adds the cache status, reason and saving, and the cache route, for an execution the cache saw', () => {
    const reason = 'miss: cli.version 2.1.327 → 2.1.330; everything else equal'
    const selection = workflowNodeSelection('run-1', 'categorise', null, [
      exec({ id: 'exec-0' }),
      exec({ id: 'exec-1', iteration: 2, cacheStatus: 'miss', cacheKey: 'a'.repeat(64), cacheReason: reason, cacheSavedUsd: 0 }),
    ])

    const execution = selection.items.find((i) => i.kind === 'execution')!
    expect(execution.id).toBe('exec-1')
    expect(execution.fields).toMatchObject({ cacheStatus: 'miss', cacheReason: reason, cacheSavedUsd: 0 })
    expect((selection.apiRoutes ?? []).map((r) => r.path)).toContain('/api/review-runs/run-1/nodes/exec-1/cache')
    expect((selection.apiRoutes ?? []).every((r) => r.method === 'GET' && r.scope === 'reviews.read')).toBe(true)
  })

  it('adds no cache fields or route when the cache was not in play', () => {
    const selection = workflowNodeSelection('run-1', 'categorise', null, [exec({})])

    const execution = selection.items.find((i) => i.kind === 'execution')!
    expect(Object.keys(execution.fields)).not.toContain('cacheStatus')
    expect(Object.keys(execution.fields)).not.toContain('cacheReason')
    expect((selection.apiRoutes ?? []).map((r) => r.path).some((p) => p.endsWith('/cache'))).toBe(false)
  })

  // GitHub #167: a node selection names the latest execution's summary, output, transcripts, artifacts and trace routes.
  it("names the execution's summary, output, transcripts, artifacts and trace routes", () => {
    const selection = workflowNodeSelection('run-1', 'categorise', null, [exec({ id: 'exec-0' }), exec({ id: 'exec-1', iteration: 2 })])

    expect((selection.apiRoutes ?? []).map((r) => r.path)).toEqual([
      '/api/review-runs/run-1/executions/exec-1/summary',
      '/api/review-runs/run-1/executions/exec-1/output',
      '/api/review-runs/run-1/executions/exec-1/transcripts',
      '/api/review-runs/run-1/executions/exec-1/artifacts',
      // GitHub #171: the execution's model-call records.
      '/api/review-runs/run-1/executions/exec-1/calls',
      '/api/review-runs/run-1/executions/exec-1/trace?content=true',
    ])
    expect((selection.apiRoutes ?? []).every((r) => r.method === 'GET' && r.scope === 'reviews.read')).toBe(true)
    // GitHub #199: the execution's link is its full-width transcript page, a URL an agent can hand a person.
    expect(selection.items.find((i) => i.kind === 'execution')!.link).toBe('/reviews/run-1/executions/exec-1/transcript')
  })

  // GitHub #199: the transcript page tells an agent its ids, attempt and content state, and the trace route for that view.
  it('describes the transcript page with the trace route for its view', () => {
    const context = executionTranscriptContribution({ runId: 'run-1', executionId: 'exec-1', execution: exec({ id: 'exec-1' }), attempt: 2, content: false, errors: [] })
    expect(context.route).toBe('/reviews/:runId/executions/:executionId/transcript')
    expect(context.ids).toEqual({ runId: 'run-1', executionId: 'exec-1' })
    expect(context.visible).toEqual({ attempt: 2, content: false })
    expect(context.apiRoutes?.[0].path).toBe('/api/review-runs/run-1/executions/exec-1/trace?attempt=2&content=true')
    expect(context.links?.[0].href).toBe('/reviews/run-1/executions/exec-1/transcript?attempt=2')
  })

  // GitHub #172: a context-plan node's ledger is in the page context, one item per file with its reason.
  it('lists the context plan ledger of a context-plan execution', () => {
    const selection = workflowNodeSelection('run-1', 'context-plan', null, [
      exec({
        nodeId: 'context-plan',
        contextPlan: {
          mode: 'rules', budgetTokens: 20_000, sharedTokens: 1_200,
          planLedger: [{ path: 'src/Tax.cs', class: 'Production', role: 'changed', decision: 'Full', reason: 'production file, changed in this scope', tokens: 1_200, by: 'rule:changed-production' }],
          budget: { sharedTokenBudget: 40_000, runTokenBudget: 80_000, groups: 4, prefixHitRate: null, prefixHitSamples: 0, expectedWrites: 4, tokens: 20_000 },
        },
      }),
    ])

    const execution = selection.items.find((i) => i.kind === 'execution')!
    expect(execution.fields).toMatchObject({ contextPlanMode: 'rules', contextPlanFiles: 1, contextPlanSharedTokens: 1_200 })
    // GitHub #172 follow-up: the groups the budget was sized for and the shared section over them.
    expect(execution.fields).toMatchObject({ contextPlanBudgetTokens: 20_000, contextPlanGroups: 4, contextPlanExtraTokens: 4_800 })
    const file = selection.items.find((i) => i.kind === 'context-plan-file')!
    expect(file).toMatchObject({ id: 'src/Tax.cs', label: 'full src/Tax.cs', body: 'production file, changed in this scope' })
    expect(file.fields).toMatchObject({ decision: 'full', by: 'rule:changed-production', tokens: 1_200 })
  })
})

/** GitHub #167: the eval page names its score, trace diff and artifacts routes and each case's run. */
describe('reviewEvalContribution', () => {
  const score = {
    evalId: 'e-2',
    suite: 'core',
    cases: [
      { case: 'cache-stale', runId: 'run-9', state: 'scored', checks: [{ expectation: 'find src/Cache.cs', passed: false, detail: '' }], recall: 0.5, noise: 1, costUsd: 0.1234, savedUsd: 0, passed: false },
    ],
    passed: 0,
    failed: 1,
    pending: 0,
    recall: 0.5,
    noise: 1,
    costUsd: 0.1234,
    savedUsd: 0,
    baselineEvalId: null,
    diff: null,
  } as ReviewEvalScoreDto

  it('names the score, trace diff against the baseline and artifacts, and the case runs', () => {
    const page = reviewEvalContribution('e-2', 'e-1', score, [])

    expect(page.area).toBe('experiments')
    expect(page.guide).toBe('experiments')
    expect(page.route).toBe('/reviews/evals/:evalId')
    expect(page.ids).toEqual({ evalId: 'e-2', baselineEvalId: 'e-1' })
    expect(page.visible).toMatchObject({ suite: 'core', failed: 1, costUsd: 0.1234 })
    expect(page.items).toEqual([
      expect.objectContaining({ kind: 'eval-case', id: 'cache-stale', link: '/reviews/run-9', fields: expect.objectContaining({ runId: 'run-9', failedChecks: ['find src/Cache.cs'] }) }),
    ])
    const paths = (page.apiRoutes ?? []).map((r) => r.path)
    expect(paths).toEqual(
      expect.arrayContaining([
        '/api/review-evals/runs/e-2?baseline=e-1',
        '/api/review-evals/runs/e-2/trace-diff?baseline=e-1',
        '/api/review-evals/runs/e-2/artifacts',
        '/api/review-runs?eval=e-2',
      ]),
    )
  })

  it('still names the routes while the score is loading and no baseline is set', () => {
    const page = reviewEvalContribution('e-2', null, null, ['Could not load the eval: boom'])

    expect(page.title).toBe('Eval e-2')
    expect(page.items).toEqual([])
    expect(page.errors).toEqual(['Could not load the eval: boom'])
    expect((page.apiRoutes ?? []).map((r) => r.path)).toContain('/api/review-evals/runs/e-2/trace-diff?baseline={baselineEvalId}')
  })
})
