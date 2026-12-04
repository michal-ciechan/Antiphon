import { describe, expect, it } from 'vitest'
import type { AgentSummaryDto } from '../../api/agents'
import type { NodeExecutionDto } from '../../api/reviewEngine'
import { agentFilesContribution, workflowNodeSelection } from './pageContexts'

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
    expect((selection.apiRoutes ?? []).map((r) => r.path)).toEqual([
      '/api/review-runs/run-1/executions/exec-1/summary',
      '/api/review-runs/run-1/nodes/exec-1/cache',
    ])
    expect((selection.apiRoutes ?? []).every((r) => r.method === 'GET' && r.scope === 'reviews.read')).toBe(true)
  })

  it('adds no cache fields or route when the cache was not in play', () => {
    const selection = workflowNodeSelection('run-1', 'categorise', null, [exec({})])

    const execution = selection.items.find((i) => i.kind === 'execution')!
    expect(Object.keys(execution.fields)).not.toContain('cacheStatus')
    expect(Object.keys(execution.fields)).not.toContain('cacheReason')
    expect((selection.apiRoutes ?? []).map((r) => r.path)).toEqual(['/api/review-runs/run-1/executions/exec-1/summary'])
  })
})
