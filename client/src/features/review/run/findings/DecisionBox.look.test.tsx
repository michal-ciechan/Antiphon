import { http, HttpResponse } from 'msw'
import { expect, test } from 'vitest'
import { server } from '../../../../test/mocks/server'
import { renderWithProviders, screen, userEvent, waitFor } from '../../../../test/utils'
import { decidedAs, decidedGateLook } from '../gateRules'
import { HUGO, NOW, disputeReason, requiredChecks, seededFinding, seededGate, seededRun } from '../runStorySeed'
import { DecisionBox } from './DecisionBox'
import { WhyStrip } from './WhyStrip'

const run = seededRun(612)
const show = (gate: ReturnType<typeof seededGate>, on = run) =>
  renderWithProviders(<DecisionBox run={on} gate={gate} findings={[]} viewer={HUGO} rulings={{}} onSent={() => {}} now={NOW} phone={false} />)

test.each([['Approve', 'success', 'Approved'], ['AnotherRound', 'warning', 'Sent back'], ['Close', 'gray', 'Closed']] as const)(
  '%s has its own colour and word', (decision, color, word) => {
    show(seededGate(run, { status: 'Done', decision, decidedBy: 'hmartin' }))
    expect(screen.getByTestId('decision-made-icon')).toHaveAttribute('data-color', color)
    expect(screen.getByTestId('decision-made')).toHaveTextContent(word)
  })

// GitHub #370
test('an approval can be undone where the server says so, also while its merge waits for a person', async () => {
  const undone: string[] = []
  server.use(http.post('/api/review-gates/:id/undo', ({ params }) => {
    undone.push(String(params.id))
    return HttpResponse.json(run)
  }))
  const approved = seededGate(run, { id: 'approved', status: 'Done', decision: 'Approve', decidedBy: 'hmartin', canUndo: true })
  const mergeGate = seededGate(run, { id: 'merge', kind: 'MergeGate' })
  const { unmount } = show(mergeGate, { ...run, gates: [approved, mergeGate] })
  expect(screen.getByTestId('decision-made')).toHaveTextContent('Approved')
  await userEvent.click(screen.getByRole('button', { name: 'Undo' }))
  await waitFor(() => expect(undone).toEqual(['approved']))
  unmount()

  show({ ...approved, canUndo: false, undoneAt: approved.openedAt, undoneBy: 'asmith' })
  expect(screen.getByTestId('decision-made')).toHaveTextContent('undone by asmith')
  expect(screen.queryByRole('button', { name: 'Undo' })).toBeNull()
})

// GitHub #371
test('an approval kept after a small push names the commit it was given for', () => {
  const earlierApproval = { login: 'hmartin', approvedHead: '3b81f0d9c2', action: 'kept' as const, lines: 4, limit: 20, why: '4 lines changed since' }
  show(seededGate(run, { status: 'Done', decision: 'Approve', decidedBy: 'hmartin', earlierApproval }))
  expect(screen.getByTestId('decision-made')).toHaveTextContent('kept from 3b81f0d after a small push')
})

test('a disputes decision looks like its rulings', () => {
  const reason = (key: string, settled: string) => disputeReason(seededFinding(612, key), 'asmith', 'x', { settled })
  const gate = (...settled: string[]) =>
    seededGate(run, { kind: 'DisputedFindings', decision: 'Approve', reasonDetails: settled.map((s, i) => reason(`F${i + 1}`, s)) })
  expect([gate('kept'), gate('upheld', 'kept'), gate('upheld', 'dismissed')].map((g) => [decidedAs(g), decidedGateLook(g).color]))
    .toEqual([['AnotherRound', 'warning'], ['mixed', 'active'], ['Approve', 'success']])
})

// GitHub #300: a person's decision does not wait for the required checks, but shows where they stand.
test('names the failing checks next to the decision', () => {
  show(seededGate(run), { ...run, checks: requiredChecks(run.subject.headSha, { failed: ['contract-tests'] }) })
  expect(screen.getByTestId('decision-box')).toHaveTextContent('Failing: contract-tests')
})

test('says when the checks were not read on the head yet, and why every later round needs a person too', () => {
  const gate = seededGate(run)
  const { unmount } = renderWithProviders(<WhyStrip run={{ ...run, checks: undefined, needsHumanApproval: true }} gate={gate} />)
  expect(screen.getByTestId('why-strip')).toHaveTextContent('not read yet')
  expect(screen.getByTestId('review-sticky-approval')).toBeInTheDocument()
  unmount()
  renderWithProviders(<WhyStrip run={{ ...run, needsHumanApproval: false }} gate={gate} />)
  expect(screen.queryByTestId('review-sticky-approval')).toBeNull()
})
