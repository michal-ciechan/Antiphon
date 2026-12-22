import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { stubApi } from '../../../stories/support/stubApi'
import { SuggestionContext } from '../../../shared/suggestions'
import { CHROME_ROUTES } from '../../../shared/chromeSeed'
import { renderWithProviders, screen, userEvent, waitFor, within } from '../../../test/utils'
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

const show = (...ids: string[]) => renderWithProviders(<SuggestionContext.Provider value={new Set(ids)}>
  <HomePage />
</SuggestionContext.Provider>)
const rail = () => within(screen.getByTestId('home-rail'))
const LOCK = /^Open .*: Lock the batch before settling$/

describe('the cockpit with its suggestions on', () => {
  it('rows: one list of jobs, idle agents folded, and a job opens in the window', async () => {
    show('cockpit-rows')
    await screen.findByRole('button', { name: LOCK })
    expect(rail().getByTestId('work-NeedsHuman')).toHaveTextContent('Write the refund entries for the 14 merchants')
    expect(rail().getByRole('button', { name: /Idle agents/ })).toHaveAttribute('aria-expanded', 'false')
    expect(screen.getByTestId('files-panel')).toBeInTheDocument()
    await userEvent.click(rail().getByRole('button', { name: LOCK }))
    expect(await screen.findByRole('dialog')).toBeInTheDocument()
    expect(window.location.search).toBe('')
  })

  it('overview: picks no agent, and a question can be answered there', async () => {
    show('cockpit-overview')
    const overview = within(await screen.findByTestId('cockpit-overview'))
    expect(screen.queryByTestId('files-panel')).not.toBeInTheDocument()
    expect(await overview.findByRole('button', { name: /send answer/i })).toBeInTheDocument()
    expect(overview.getByRole('region', { name: 'Hosts' })).toBeInTheDocument()
  })

  it('job: a job opens on the page, stays in the address, and Back returns', async () => {
    show('cockpit-rows', 'cockpit-overview', 'cockpit-job')
    await userEvent.click(await screen.findByRole('button', { name: LOCK }))
    const pane = within(await screen.findByTestId('job-pane'))
    expect(pane.getByTestId('job-head')).toHaveTextContent('Lock the batch before settling')
    expect(new URLSearchParams(window.location.search).get('job')).toBe(keyOfJob(2))
    expect(await pane.findByTestId('files-panel')).toBeInTheDocument()
    expect(pane.getByTestId('chat-panel')).toBeInTheDocument()
    await userEvent.click(pane.getByRole('button', { name: 'Back' }))
    await waitFor(() => expect(screen.getByTestId('cockpit-overview')).toBeInTheDocument())
  })

  it("job: works from today's rail too", async () => {
    show('cockpit-job')
    await userEvent.click(await rail0(/Write the refund entries/))
    expect(await screen.findByTestId('job-head')).toHaveTextContent('Write the refund entries')
    expect(await screen.findByRole('button', { name: /send answer/i })).toBeInTheDocument()
  })
})

async function rail0(text: RegExp) {
  await screen.findByTestId('home-rail')
  return rail().findByText(text)
}
