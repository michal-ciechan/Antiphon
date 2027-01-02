import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import type { AgentSummaryDto } from '../../../api/agents'
import type { AgentTaskDetailDto, AgentTaskSummaryDto } from '../../../api/agentTasks'
import { status, stubApi, type StubRoutes } from '../../../stories/support/stubApi'
import { CHROME_ROUTES } from '../../../shared/chromeSeed'
import { MOUNT, renderWithProviders, screen, userEvent, waitFor, within } from '../../../test/utils'
import { HomePage } from '../HomePage'
import { COCKPIT_ROUTES, keyOfJob } from './cockpitSeed'

vi.mock('../../agents/FilesReviewPanel',
  () => ({ FilesReviewPanel: ({ agentId }: { agentId: string }) => <div data-testid="files-panel">{agentId}</div> }))
vi.mock('../../agents/SessionTranscriptPanel', () => ({
  SessionTranscriptPanel: ({ sessionId, withComposer, task }: { sessionId: string; withComposer?: boolean; task?: { taskId: string } }) =>
    <div data-testid="chat-panel" data-composer={String(Boolean(withComposer))} data-task={task?.taskId ?? ''}>{sessionId}</div>,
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

  it("keeps a card's older worker: its name and transcript come from the job when neither list holds it (CARD-2932)", async () => {
    restore()
    const tasks = COCKPIT_ROUTES['GET /api/agent-tasks'] as { items: AgentTaskSummaryDto[] }
    const worker = tasks.items.find((task) => task.title === 'Webhook signature check')!
    // Review round 2: the agent list does not hold the stopped worker; asked for by id, it is not found (never the lead).
    const agentById = COCKPIT_ROUTES['GET /api/agents/:id'] as Reply
    let details = 0
    restore = stubApi({ ...COCKPIT_ROUTES, ...CHROME_ROUTES, ...COCKPIT_ROUTES,
      'GET /api/agent-tasks': { ...tasks, items: tasks.items.filter((task) => task !== worker) },
      'GET /api/agent-tasks/:id': (call) => { details++; return detailReply(call) },
      'GET /api/agents/:id': (call) => (call.params.id === worker.agentId ? status(404) : agentById(call)) })
    window.history.replaceState(null, '', `/cockpit?job=${encodeURIComponent(keyOfJob(26))}`)
    show()
    const pane = within(await screen.findByTestId('job-pane', {}, MOUNT))
    await waitFor(() => expect(details).toBeGreaterThan(0))
    expect(await pane.findByTestId('chat-panel')).toHaveTextContent(worker.agentSessionId!)
    expect(pane.getByTestId('job-head')).toHaveTextContent(worker.agentName!)
    // The worker finished: its transcript has no message box, and the job reads as a report.
    expect(pane.getByTestId('chat-panel')).toHaveAttribute('data-composer', 'false')
    expect(pane.queryByText('Brief and events')).not.toBeInTheDocument()
  })

  it("the job's box is given its task, so it sends to the task and never to the session (CARD-2932 review round 3)", async () => {
    const tasks = COCKPIT_ROUTES['GET /api/agent-tasks'] as { items: AgentTaskSummaryDto[] }
    const running = tasks.items.find((task) => task.title === 'Lock the batch before settling')!
    window.history.replaceState(null, '', `/cockpit?job=${encodeURIComponent(keyOfJob(2))}`)
    show()
    const pane = within(await screen.findByTestId('job-pane', {}, MOUNT))
    await waitFor(() => expect(pane.getByTestId('chat-panel')).toHaveAttribute('data-composer', 'true'))
    expect(pane.getByTestId('chat-panel')).toHaveAttribute('data-task', running.id)
  })

  it('reads a stale detail again when the feed and the agent show the live session, with no box until they agree (CARD-2932 review round 3)', async () => {
    // The task is older than the task list; the cached detail still says its last attempt succeeded in another session.
    restore()
    const tasks = COCKPIT_ROUTES['GET /api/agent-tasks'] as { items: AgentTaskSummaryDto[] }
    const running = tasks.items.find((task) => task.title === 'Lock the batch before settling')!
    let details = 0
    restore = stubApi({ ...COCKPIT_ROUTES, ...CHROME_ROUTES, ...COCKPIT_ROUTES,
      'GET /api/agent-tasks': { ...tasks, items: tasks.items.filter((task) => task !== running) },
      'GET /api/agent-tasks/:id': (call) => {
        const fresh = detailReply(call) as AgentTaskDetailDto
        if (call.params.id !== running.id) return fresh
        details++
        return details === 1
          ? { ...fresh, summary: { ...fresh.summary, status: 'Succeeded', agentSessionId: 'session-old' } }
          : { ...fresh, summary: { ...fresh.summary, attempt: fresh.summary.attempt + 1 } }
      } })
    window.history.replaceState(null, '', `/cockpit?job=${encodeURIComponent(keyOfJob(2))}`)
    show()
    const pane = within(await screen.findByTestId('job-pane', {}, MOUNT))
    // The stale detail's session may show for a moment, never with a box; the detail read again gives the live one.
    await waitFor(() => expect(pane.getByTestId('chat-panel')).toHaveTextContent(running.agentSessionId!))
    expect(pane.getByTestId('chat-panel')).toHaveAttribute('data-composer', 'true')
    expect(details).toBe(2)
    expect(pane.queryByText('session-old')).not.toBeInTheDocument()
  })

  it('a retry waiting for its session shows no transcript while the feed still holds its first worker (CARD-2932 review round 2, CARD-2935)', async () => {
    restore()
    const tasks = COCKPIT_ROUTES['GET /api/agent-tasks'] as { items: AgentTaskSummaryDto[] }
    const first = tasks.items.find((task) => task.title === 'Lock the batch before settling')!
    const retry: AgentTaskSummaryDto = {
      ...first, attempt: first.attempt + 1, status: 'Queued', agentId: null, agentName: null, agentSessionId: null, dispatchedAt: null,
    }
    let details = 0
    restore = stubApi({ ...COCKPIT_ROUTES, ...CHROME_ROUTES, ...COCKPIT_ROUTES,
      'GET /api/agent-tasks': { ...tasks, items: tasks.items.map((task) => (task === first ? retry : task)) },
      'GET /api/agent-tasks/:id': (call) => {
        const detail = detailReply(call) as AgentTaskDetailDto
        if (call.params.id !== first.id) return detail
        details++
        return { ...detail, summary: retry, session: null }
      } })
    window.history.replaceState(null, '', `/cockpit?job=${encodeURIComponent(keyOfJob(2))}`)
    show()
    const pane = within(await screen.findByTestId('job-pane', {}, MOUNT))
    expect(await pane.findByText('Waiting for its new session.')).toBeInTheDocument()
    await waitFor(() => expect(details).toBeGreaterThan(0))
    expect(pane.queryByTestId('chat-panel')).not.toBeInTheDocument()
    expect(pane.getByTestId('job-head')).not.toHaveTextContent(first.agentName!)
  })
})

type Reply = (call: Parameters<Extract<StubRoutes[string], (...args: never[]) => unknown>>[0]) => unknown
const detailReply: Reply = (call) => (COCKPIT_ROUTES['GET /api/agent-tasks/:id'] as Reply)(call)
