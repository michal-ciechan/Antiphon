import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import type { AgentTaskSummaryDto } from '../../../api/agentTasks'
import { stubApi } from '../../../stories/support/stubApi'
import { CHROME_ROUTES } from '../../../shared/chromeSeed'
import { MOUNT, renderWithProviders, screen, userEvent, waitFor, within } from '../../../test/utils'
import { HomePage } from '../HomePage'
import { COCKPIT_ROUTES, keyOfJob } from './cockpitSeed'

vi.mock('../../agents/FilesReviewPanel',
  () => ({ FilesReviewPanel: ({ agentId }: { agentId: string }) => <div data-testid="files-panel">{agentId}</div> }))
vi.mock('../../agents/SessionTranscriptPanel', () => ({
  SessionTranscriptPanel: ({ sessionId, withComposer }: { sessionId: string; withComposer?: boolean }) =>
    <div data-testid="chat-panel" data-composer={String(Boolean(withComposer))}>{sessionId}</div>,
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

  it("keeps a card's older worker: its name and transcript come from the job when neither list holds it (CARD-2932)", async () => {
    restore()
    const tasks = COCKPIT_ROUTES['GET /api/agent-tasks'] as { items: AgentTaskSummaryDto[] }
    const worker = tasks.items.find((task) => task.title === 'Webhook signature check')!
    restore = stubApi({ ...COCKPIT_ROUTES, ...CHROME_ROUTES, ...COCKPIT_ROUTES,
      'GET /api/agent-tasks': { ...tasks, items: tasks.items.filter((task) => task !== worker) } })
    window.history.replaceState(null, '', `/cockpit?job=${encodeURIComponent(keyOfJob(26))}`)
    show()
    const pane = within(await screen.findByTestId('job-pane', {}, MOUNT))
    expect(await pane.findByTestId('chat-panel')).toHaveTextContent(worker.agentSessionId!)
    expect(pane.getByTestId('job-head')).toHaveTextContent(worker.agentName!)
    // The worker finished: its transcript has no message box, and the job reads as a report.
    expect(pane.getByTestId('chat-panel')).toHaveAttribute('data-composer', 'false')
    expect(pane.queryByText('Brief and events')).not.toBeInTheDocument()
  })
})
