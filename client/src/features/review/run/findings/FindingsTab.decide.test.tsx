import { HttpResponse, http } from 'msw'
import { afterEach, beforeEach, expect, test } from 'vitest'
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

const show = (viewer = HUGO, patch: Partial<typeof gate> = {}, open?: string, suggestions: 'all' | ReadonlySet<string> = new Set()) =>
  renderWithProviders(
    <SuggestionContext.Provider value={suggestions}>
      <FindingsTab run={{ ...run, gates: [{ ...gate, ...patch }] }} findings={REFUND_FINDINGS} viewer={viewer} now={NOW}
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

test('settling a dispute for the person rules on the finding', async () => {
  const user = userEvent.setup()
  show(HUGO, {}, 'F3')
  await user.click(within(screen.getByTestId('dispute-sides')).getByTestId('dispute-drop'))
  expect(screen.getByTestId('decision-tally')).toHaveTextContent('1 let go')
})

test('the page offers and promises nothing the server cannot do yet', async () => {
  const user = userEvent.setup()
  const { unmount } = show(HUGO, {}, 'F3')
  const sides = screen.getByTestId('dispute-sides')
  expect(sides).not.toHaveTextContent('stop the merge')
  await user.click(within(sides).getByTestId('dispute-drop'))
  expect(screen.queryByTestId('suggest-rule')).toBeNull()
  expect(screen.queryByRole('button', { name: 'Send back to an agent' })).toBeNull()
  expect(screen.queryByText(/covers small later pushes/)).toBeNull()
  unmount()
  show(ALICE, { viewerCanDecide: false }, 'F5')
  expect(screen.queryByTestId('dispute-drop')).not.toBeInTheDocument()
})

const LATER = new Set(['waits-for-server'])
test('later: a won dispute offers a rule', async () => {
  const user = userEvent.setup()
  show(HUGO, {}, 'F3', LATER)
  const sides = screen.getByTestId('dispute-sides')
  expect(sides).toHaveTextContent('does not stop the merge')
  await user.click(within(sides).getByTestId('dispute-drop'))
  expect(within(sides).getByTestId('suggest-rule')).toBeInTheDocument()
})

test('later: an author settles a minor dispute, and waits on a bigger one', () => {
  const blocked = { viewerCanDecide: false }
  const { unmount } = show(ALICE, blocked, 'F5', LATER)
  expect(screen.getByTestId('dispute-drop')).toHaveTextContent('I am right: drop it')
  unmount()
  show(ALICE, blocked, 'F3', LATER)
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
