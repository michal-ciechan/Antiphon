import { HttpResponse, http } from 'msw'
import { afterEach, expect, test, vi } from 'vitest'
import type { FindingStatus, GateDecisionRequest, GateReasonDto, ReviewFindingDto, ReviewGateDto, ReviewViewerDto } from '../../../../api/reviewEngine'
import { server } from '../../../../test/mocks/server'
import { renderWithProviders, screen, userEvent, waitFor, within } from '../../../../test/utils'
import { createFakeReviewApi } from '../../fake/fakeReviewApi'
import * as seed from '../../fake/seed'
import { forceReviewApiMode } from '../../reviewApi'
import { FindingsTab } from './FindingsTab'

// GitHub #336: a decision about disputes takes one ruling per finding still disputed, shows what was settled elsewhere and by whom, and says
// afterwards how it came out. The rulings are pressed in the findings list; the box above it sends them.
const now = Date.parse('2026-12-17T18:00:00Z')
const fake = createFakeReviewApi({ latencyMs: 0, now: () => now })
const viewer: ReviewViewerDto = { login: 'hmartin', displayName: null, teams: ['payments-core'] }

afterEach(() => forceReviewApiMode(null))

function reason(key: string, extra: Partial<GateReasonDto> = {}): GateReasonDto {
  return { kind: 'disputed-finding', text: `${key} (minor): disputed by dana: "by design"; the adjudicator leaned to holding it`, findingKey: key, title: `Title of ${key}`, ...extra }
}

async function disputeGate(reasons: GateReasonDto[], statuses: Record<string, FindingStatus>, gateExtra: Partial<ReviewGateDto> = {}) {
  const listed = (await fake.listRuns({})).items.find((r) => r.status === 'AtGate')!
  const run = await fake.getRun(listed.id)
  const base = run.gates.find((g) => g.status !== 'Done')!
  const gate: ReviewGateDto = {
    ...base,
    kind: 'DisputedFindings',
    status: 'Unassigned',
    allowedDecisions: ['Approve', 'AnotherRound', 'Close'],
    viewerCanDecide: true,
    viewerCannotDecideReason: null,
    reasons: reasons.map((r) => r.text),
    reasonDetails: reasons,
    decision: null,
    decidedAt: null,
    decidedBy: null,
    ...gateExtra,
  }
  const template = (await fake.listFindings(run.id)).items[0]
  const findings: ReviewFindingDto[] = Object.entries(statuses).map(([key, status]) => ({ ...template, id: `id-${key}`, key, title: `Title of ${key}`, status }))
  return { run, gate, findings }
}

const requests = () => {
  const sent: GateDecisionRequest[] = []
  server.use(
    http.get('/api/review-runs/:id/findings/dropped', () => HttpResponse.json({ items: [] })),
    http.post('/api/review-gates/:id/decision', async ({ request }) => {
      sent.push((await request.json()) as GateDecisionRequest)
      return HttpResponse.json({})
    }),
  )
  return sent
}
const show = ({ run, gate, findings }: Awaited<ReturnType<typeof disputeGate>>) =>
  renderWithProviders(<FindingsTab run={{ ...run, gates: [gate] }} findings={findings} viewer={viewer} now={now} />)

test('GH336_a_finding_settled_elsewhere_says_so_and_takes_no_ruling', async () => {
  requests()
  show(await disputeGate(
    [reason('F5', { settled: 'dismissed', settledBy: 'mcoder', settledAt: '2026-12-17T17:50:00Z' }), reason('F10')],
    { F5: 'Dismissed', F10: 'Disputed' },
  ))
  expect(await screen.findByTestId('disputed-finding-settled-F5')).toHaveTextContent('settled: dismissed by mcoder')
  expect(screen.getByTestId('rule-drop-F10')).toBeInTheDocument()
  expect(screen.queryByTestId('rule-drop-F5')).toBeNull()
  expect(screen.getByTestId('decision-disputes')).toHaveTextContent('Rule on F10 first')
})

test('GH336_a_listed_finding_no_longer_disputed_needs_no_ruling_before_the_server_marks_it', async () => {
  requests()
  show(await disputeGate([reason('F5'), reason('F10')], { F5: 'Disputed', F10: 'Accepted' }))
  expect(await screen.findByTestId('decision-disputes')).toHaveTextContent('Rule on F5 first')
})

test('C2599_a_finding_settled_on_the_gate_and_disputed_again_is_not_ruled_on_here', async () => {
  requests()
  show(await disputeGate([reason('F5', { settled: 'accepted', settledBy: 'lee' }), reason('F10')], { F5: 'Disputed', F10: 'Disputed' }))
  expect(await screen.findByTestId('decision-disputes')).toHaveTextContent('Rule on F10 first')
})

test('GH336_sends_a_ruling_per_finding_when_they_go_opposite_ways', async () => {
  forceReviewApiMode('http')
  const sent = requests()
  const user = userEvent.setup()
  show(await disputeGate([reason('F5'), reason('F10')], { F5: 'Disputed', F10: 'Disputed' }))
  const settle = await screen.findByTestId('decision-disputes')
  expect(settle).toBeDisabled()
  await user.click(screen.getByTestId('rule-drop-F5'))
  expect(settle).toBeDisabled()
  await user.click(screen.getByTestId('rule-fix-F10'))
  await user.click(settle)
  await waitFor(() => expect(sent).toHaveLength(1))
  expect(sent[0].findings).toEqual({ F5: 'Approve', F10: 'AnotherRound' })
})

test('C2599_a_changed_mind_replaces_the_first_ruling', async () => {
  forceReviewApiMode('http')
  const sent = requests()
  const user = userEvent.setup()
  show(await disputeGate([reason('F5')], { F5: 'Disputed' }))
  await user.click(await screen.findByTestId('rule-drop-F5'))
  await user.click(screen.getByTestId('finding-group-done'))
  await user.click(screen.getByTestId('rule-undo-F5'))
  await user.click(screen.getByTestId('rule-fix-F5'))
  await user.click(screen.getByTestId('decision-disputes'))
  await waitFor(() => expect(sent).toEqual([{ decision: 'AnotherRound', findings: { F5: 'AnotherRound' } }]))
})

test('GH336_leaving_them_undecided_needs_no_ruling', async () => {
  forceReviewApiMode('http')
  const sent = requests()
  const user = userEvent.setup()
  show(await disputeGate([reason('F5'), reason('F10')], { F5: 'Disputed', F10: 'Disputed' }))
  await user.click(await screen.findByRole('button', { name: 'Leave undecided' }))
  await waitFor(() => expect(sent).toEqual([{ decision: 'Close' }]))
})

const done = { status: 'Done' as const, decision: 'Approve' as const, decidedBy: 'hmartin', decidedAt: '2026-12-17T17:55:00Z' }
const every = 'superseded: every disputed finding on it was settled'
test.each([
  ['mixed rulings', [reason('F5', { settled: 'upheld' }), reason('F10', { settled: 'kept' })], done, 'Settled finding by finding'],
  ['all kept, whatever the stored decision says', [reason('F5', { settled: 'kept' })], done, 'Antiphon was right'],
  ['an old record without rulings', [reason('F5')], done, 'The author was right'],
  ['every finding settled elsewhere', [reason('F5', { settled: 'dismissed' })], { ...done, decision: null, decidedBy: null, reasons: [every] },
    'Every finding was settled elsewhere'],
  ['a push', [reason('F5')], { ...done, decision: null, decidedBy: null, reasons: ['superseded: a push moved the head to ccccccc'] }, 'Superseded'],
])('GH336_a_decided_dispute_says_how_it_came_out: %s', async (_name, reasons, gate, label) => {
  requests()
  show(await disputeGate(reasons, { F5: 'Open', F10: 'Open' }, gate))
  expect(within(await screen.findByTestId('decision-made')).getByText(label)).toBeInTheDocument()
})

test('C2599_the_recorded_settlement_survives_a_later_decision', async () => {
  const history = { settled: 'accepted', settledBy: 'lee', settledAt: '2026-12-17T17:50:00Z' }
  const options = { latencyMs: 0, now: () => now, actor: () => 'hmartin' }
  const id = seed.runIdFor(618)
  const data = seed.createSeed(now)
  const seeded = data.runs.find((r) => r.id === id)!.gates.find((g) => g.kind === 'DisputedFindings')!
  const recorded = reason('F1', history)
  seeded.reasonDetails = [recorded]
  seeded.reasons = [recorded.text]
  const create = vi.spyOn(seed, 'createSeed').mockReturnValueOnce(data)
  let typed: ReturnType<typeof createFakeReviewApi>
  try {
    typed = createFakeReviewApi(options)
  } finally {
    create.mockRestore()
  }
  const legacy = createFakeReviewApi(options)
  try {
    const status = async (api: typeof typed) => (await api.listFindings(id)).items.find((f) => f.key === 'F1')!.status
    expect(await status(typed)).toBe('Disputed')
    await typed.decideGate(seeded.id, { decision: 'Approve' })
    expect(await status(typed)).toBe('Disputed')
    expect((await typed.getRun(id)).gates.find((g) => g.id === seeded.id)!.reasonDetails).toEqual([recorded])

    const textOnly = (await legacy.getRun(id)).gates.find((g) => g.kind === 'DisputedFindings')!
    expect(textOnly.reasonDetails ?? []).toHaveLength(0)
    expect(await status(legacy)).toBe('Disputed')
    await legacy.decideGate(textOnly.id, { decision: 'Approve' })
    expect(await status(legacy)).toBe('Dismissed')
  } finally {
    typed.dispose()
    legacy.dispose()
  }
})
