import { HttpResponse, http } from 'msw'
import { notifications } from '@mantine/notifications'
import { afterEach, beforeEach, expect, test, vi } from 'vitest'
import { SuggestionContext } from '../../../../shared/suggestions'
import { server } from '../../../../test/mocks/server'
import { renderWithProviders, screen, userEvent, waitFor, within } from '../../../../test/utils'
import { forceReviewApiMode } from '../../reviewApi'
import { ALICE, HUGO, NOW, seededGate, seededRun } from '../runStorySeed'
import { DROPPED, REFUND_FINDINGS } from './findingStorySeed'
import { FindingsTab } from './FindingsTab'

const run = seededRun(612)
const gate = seededGate(run)
let sent: { path: string; body: unknown }[] = []

beforeEach(() => {
  forceReviewApiMode('http')
  sent = []
  const record = async ({ request }: { request: Request }) => {
    sent.push({ path: new URL(request.url).pathname.split('/').at(-1)!, body: await request.json() })
    return HttpResponse.json(request.url.endsWith('/decision') ? run : { items: [] })
  }
  server.use(
    http.get('/api/review-runs/:id/findings/dropped', () => HttpResponse.json({ items: DROPPED })),
    http.post('/api/review-runs/:id/responses', record),
    http.post('/api/review-gates/:id/decision', record),
  )
})
afterEach(() => forceReviewApiMode(null))

const show = (viewer = HUGO, patch: Partial<typeof gate> = {}, open?: string, suggestions: 'all' | ReadonlySet<string> = new Set(),
  findings = REFUND_FINDINGS) =>
  renderWithProviders(
    <SuggestionContext.Provider value={suggestions}>
      <FindingsTab run={{ ...run, gates: [{ ...gate, ...patch }] }} findings={findings} viewer={viewer} now={NOW}
        initialFindingKey={open} />
    </SuggestionContext.Provider>,
  )

test('approving over a blocker asks why, folds the row, then records the reason before the decision', async () => {
  const user = userEvent.setup()
  show()
  await user.click(screen.getByTestId('decision-approve'))
  expect(sent).toEqual([])
  await user.click(screen.getByTestId('rule-drop-F1'))
  await user.click(within(screen.getByTestId('why-let-go')).getByRole('button', { name: 'By design' }))
  expect(screen.queryByTestId('finding-group-must')).not.toBeInTheDocument()
  await user.click(screen.getByTestId('decision-approve'))
  await waitFor(() => expect(sent).toHaveLength(2))
  expect(sent[0]).toMatchObject({ path: 'responses', body: { responses: [{ action: 'NotABlocker', reasonCategory: 'ByDesign' }] } })
  expect(sent[1]).toEqual({ path: 'decision', body: { decision: 'Approve' } })
})

test('a ruling can be taken back from the folded line', async () => {
  const user = userEvent.setup()
  show()
  await user.click(screen.getByTestId('rule-fix-F1'))
  expect(screen.getByTestId('decision-tally')).toHaveTextContent('1 to fix')
  await user.click(screen.getByTestId('finding-group-done'))
  await user.click(screen.getByTestId('rule-undo-F1'))
  expect(screen.getByTestId('decision-tally')).toHaveTextContent('1 needs your ruling')
})

test('the author answers in the same place and cannot decide', async () => {
  const user = userEvent.setup()
  show(ALICE, { viewerCanDecide: false, viewerCannotDecideReason: "authors can't decide their own gate." })
  expect(screen.queryByTestId('decision-approve')).not.toBeInTheDocument()
  expect(screen.getByTestId('decision-blocked')).toHaveTextContent("authors can't decide their own review.")
  await user.click(screen.getByTestId('answer-fix-F1'))
  expect(screen.getByTestId('review-submit-replies')).toHaveTextContent('Post 1 reply')
})

test('a dispute says whether it stops the merge, by the server\'s word and not the severity', () => {
  const says = (blocksMerge: boolean) => REFUND_FINDINGS.map((f) => (f.key === 'F3' ? { ...f, blocksMerge } : f))
  const { unmount } = show(HUGO, {}, 'F3', new Set(), says(true))
  expect(screen.getByTestId('dispute-sides')).toHaveTextContent('stops the merge')
  unmount()
  show(HUGO, {}, 'F3', new Set(), says(false))
  expect(screen.getByTestId('dispute-sides')).toHaveTextContent('does not stop the merge')
})

test('settling a dispute for the person rules on the finding', async () => {
  const user = userEvent.setup()
  show(HUGO, {}, 'F3')
  await user.click(within(screen.getByTestId('dispute-sides')).getByTestId('dispute-drop'))
  expect(screen.getByTestId('decision-tally')).toHaveTextContent('1 let go')
})

const canFix = (patch: object = {}) => server.use(
  http.get('/api/review-runs/:id/change', () => HttpResponse.json({ runId: run.id, repo: 'acme/widgets', prNumber: 612, headRef: 'x',
    builtBy: null, fixes: [], openFindings: 3, canFix: true, ...patch })))
const agentButton = () => screen.getByRole('button', { name: 'Send back to an agent' })
const ready = () => waitFor(() => expect(agentButton()).toHaveAttribute('aria-disabled', 'false'))

test('sending to an agent sends it back first, then starts the agent on what was marked Fix, disputed or not', async () => {
  const user = userEvent.setup()
  const shown = vi.spyOn(notifications, 'show')
  canFix()
  server.use(http.post('/api/review-runs/:id/fix', async ({ request }) => {
    sent.push({ path: 'fix', body: await request.json() })
    return HttpResponse.json({ fix: { mode: 'resumed' }, alreadyRunning: false }, { status: 201 })
  }))
  show()
  expect(agentButton()).toHaveAttribute('aria-disabled', 'true')
  await user.click(screen.getByTestId('rule-fix-F1'))
  await user.click(screen.getByTestId('rule-fix-F3'))
  await user.click(screen.getByRole('button', { name: 'Add a note' }))
  await user.type(screen.getByRole('textbox', { name: 'Note' }), 'Keep the retry')
  await ready()
  await user.click(agentButton())
  await waitFor(() => expect(sent).toHaveLength(2))
  expect(sent[0]).toMatchObject({ path: 'decision', body: { decision: 'AnotherRound' } })
  const ids = ['F1', 'F3'].map((key) => REFUND_FINDINGS.find((f) => f.key === key)!.id)
  expect(sent[1]).toEqual({ path: 'fix', body: { findingIds: ids, note: 'Keep the retry' } })
  await waitFor(() => expect(shown).toHaveBeenCalledWith(expect.objectContaining({ title: 'Sent back, and an agent is on it' })))
  shown.mockRestore()
})

test('when the agent cannot start the page says it was still sent back', async () => {
  const user = userEvent.setup()
  const shown = vi.spyOn(notifications, 'show')
  canFix()
  server.use(http.post('/api/review-runs/:id/fix', () =>
    HttpResponse.json({ title: 'Conflict', detail: 'No project has a local checkout.', status: 409 }, { status: 409 })))
  show()
  await user.click(screen.getByTestId('rule-fix-F1'))
  await ready()
  await user.click(agentButton())
  await waitFor(() => expect(shown).toHaveBeenCalledWith(expect.objectContaining({ title: 'Sent back, but no agent started',
    message: expect.stringContaining('No project has a local checkout.') })))
  shown.mockRestore()
})

test('an agent is not offered while one is already fixing', async () => {
  const user = userEvent.setup()
  canFix({ canFix: false, cannotFixReason: 'A fix is already running.' })
  show()
  await user.click(screen.getByTestId('rule-fix-F1'))
  await user.hover(agentButton())
  expect(await screen.findByText('A fix is already running.')).toBeInTheDocument()
  await user.click(agentButton())
  expect(sent).toEqual([])
})

// GitHub #371
test('it says that an approval covers small later pushes only where that rule is on', () => {
  const words = 'Approving also covers small later pushes. A big push asks you again.'
  const box = (smallPushLines: number | null) => renderWithProviders(
    <FindingsTab run={{ ...run, gates: [gate], smallPushLines }} findings={REFUND_FINDINGS} viewer={HUGO} now={NOW} />)
  const { unmount } = box(null)
  expect(screen.queryByText(words)).toBeNull()
  unmount()
  box(20)
  expect(screen.getByText(words)).toBeInTheDocument()
})

test('a won dispute suggests a rule, and says why when it is refused', async () => {
  const user = userEvent.setup()
  const rules: unknown[] = []
  server.use(http.post('/api/review-learn/suggestions', async ({ request }) => {
    rules.push(await request.json())
    return rules.length > 1 ? HttpResponse.json({ id: 'p1', status: 'proposed' })
      : HttpResponse.json({ title: 'Bad request', detail: 'No layer to write to.', status: 400 }, { status: 400 })
  }))
  show(HUGO, {}, 'F3')
  const sides = screen.getByTestId('dispute-sides')
  await user.click(within(sides).getByTestId('dispute-drop'))
  const box = within(sides).getByTestId('suggest-rule')
  await user.click(within(box).getByRole('button', { name: 'Suggest this rule' }))
  expect(await within(box).findByRole('alert')).toHaveTextContent('Not added: No layer to write to.')
  await user.click(within(box).getByRole('button', { name: 'Suggest this rule' }))
  expect(await within(box).findByRole('status')).toHaveTextContent('Added to Suggested rule changes')
  expect(rules[1]).toMatchObject({ findingId: REFUND_FINDINGS.find((f) => f.key === 'F3')!.id, text: expect.stringContaining('Do not raise this when:') })
})

test('an author settles a dispute the server lets them settle, and waits on the others', () => {
  const blocked = { viewerCanDecide: false }
  const { unmount } = show(ALICE, blocked, 'F5')
  expect(screen.getByTestId('dispute-drop')).toHaveTextContent('I am right: drop it')
  unmount()
  show(ALICE, blocked, 'F3')
  expect(screen.queryByTestId('dispute-drop')).not.toBeInTheDocument()
  expect(screen.getByTestId('dispute-sides')).toHaveTextContent('Waiting for somebody in payments-core')
})

test('says how many findings were thrown away and shows why', async () => {
  const user = userEvent.setup()
  show()
  expect(await screen.findByText('Antiphon threw away 3 more')).toBeInTheDocument()
  await user.click(screen.getByText('see why'))
  expect(await screen.findByText('disproved by the verifier (p=0.12)')).toBeInTheDocument()
})
