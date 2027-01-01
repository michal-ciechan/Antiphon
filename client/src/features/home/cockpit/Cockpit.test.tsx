import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import type { AgentSummaryDto } from '../../../api/agents'
import { stubApi } from '../../../stories/support/stubApi'
import { CHROME_ROUTES } from '../../../shared/chromeSeed'
import { MOUNT, renderWithProviders, screen, userEvent, waitFor, within } from '../../../test/utils'
import { HomePage } from '../HomePage'
import { COCKPIT_ROUTES, keyOfJob } from './cockpitSeed'

vi.mock('../../agents/FilesReviewPanel',
  () => ({ FilesReviewPanel: ({ agentId }: { agentId: string }) => <div data-testid="files-panel">{agentId}</div> }))
vi.mock('../../agents/SessionTranscriptPanel', () => ({
  SessionTranscriptPanel: ({ sessionId }: { sessionId: string }) => <div data-testid="chat-panel">{sessionId}</div>,
}))

let restore: () => void
beforeEach(() => {
  window.localStorage.clear()
  window.history.replaceState(null, '', '/cockpit')
  restore = stubApi({ ...COCKPIT_ROUTES, ...CHROME_ROUTES, ...COCKPIT_ROUTES })
})
afterEach(() => {
  restore()
  window.history.replaceState(null, '', '/')
})

const show = () => renderWithProviders(<HomePage />)
const rail = () => within(screen.getByTestId('home-rail'))
const LOCK = /^Open .*: Lock the batch before settling$/

describe('the cockpit', () => {
  it('lists every job once, folds idle agents, and picks nobody until you choose', async () => {
    show()
    await screen.findByRole('button', { name: LOCK }, MOUNT)
    expect(rail().getByTestId('work-NeedsHuman')).toHaveTextContent('Write the refund entries for the 14 merchants')
    expect(rail().getByRole('button', { name: /Idle agents/ })).toHaveAttribute('aria-expanded', 'false')
    expect(screen.queryByTestId('files-panel')).not.toBeInTheDocument()
  })

  it('answers a question from the overview, beside the hosts', async () => {
    show()
    const overview = within(await screen.findByTestId('cockpit-overview', {}, MOUNT))
    expect(await overview.findByRole('button', { name: /send answer/i })).toBeInTheDocument()
    expect(overview.getByRole('region', { name: 'Hosts' })).toBeInTheDocument()
  })

  it('opens a job on the page, keeps it in the address, and Back returns', async () => {
    show()
    await userEvent.click(await screen.findByRole('button', { name: LOCK }, MOUNT))
    const pane = within(await screen.findByTestId('job-pane'))
    expect(pane.getByTestId('job-head')).toHaveTextContent('Lock the batch before settling')
    expect(new URLSearchParams(window.location.search).get('job')).toBe(keyOfJob(2))
    expect(await pane.findByTestId('files-panel')).toBeInTheDocument()
    expect(pane.getByTestId('chat-panel')).toBeInTheDocument()
    await userEvent.click(pane.getByRole('button', { name: 'Back' }))
    await waitFor(() => expect(screen.getByTestId('cockpit-overview')).toBeInTheDocument())
  })

  it.each([['it', false], ['every agent', true]])("loads a job's agent on its own when the list leaves %s out", async (_, all) => {
    restore()
    const list = COCKPIT_ROUTES['GET /api/agents'] as AgentSummaryDto[]
    const worker = list.find((agent) => agent.name === 'task-7a5c2000')!
    restore = stubApi({ ...CHROME_ROUTES, ...COCKPIT_ROUTES, 'GET /api/agents': all ? [] : list.filter((agent) => agent !== worker),
      [`GET /api/agents/${worker.id}`]: worker })
    show()
    await userEvent.click(await screen.findByRole('button', { name: LOCK }, MOUNT))
    expect(await screen.findByTestId('files-panel')).toHaveTextContent(worker.id)
    expect(screen.getByTestId('chat-panel')).toHaveTextContent(worker.persistentSessionId!)
  })
})
