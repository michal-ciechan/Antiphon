import { describe, expect, it } from 'vitest'
import type { AgentSummaryDto } from '../../api/agents'
import { agentFilesContribution } from './pageContexts'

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
