import { notifications } from '@mantine/notifications'
import { HttpResponse, http } from 'msw'
import { afterEach, describe, expect, it, vi } from 'vitest'
import type { FindingStatus, GateDecisionRequest, GateReasonDto, ReviewFindingDto, ReviewGateDto, ReviewViewerDto } from '../../../api/reviewEngine'
import { server } from '../../../test/mocks/server'
import { renderWithProviders, screen, userEvent, waitFor, within } from '../../../test/utils'
import { createFakeReviewApi } from '../fake/fakeReviewApi'
import * as seed from '../fake/seed'
import { forceReviewApiMode } from '../reviewApi'
import { GatePanel } from './GatePanel'

// GitHub #336: a disputed findings gate shows each listed finding's live status and who settled it, takes a decision per finding
// (with "apply to all"), and its choices say which side they agree with.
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

describe('GH336 disputed findings gate', () => {
  it('shows a finding settled elsewhere as settled, by whom, and offers a choice only for the one still disputed', async () => {
    const { run, gate, findings } = await disputeGate(
      [reason('F5', { settled: 'dismissed', settledBy: 'mcoder', settledAt: '2026-12-17T17:50:00Z' }), reason('F10')],
      { F5: 'Dismissed', F10: 'Disputed' },
    )
    renderWithProviders(<GatePanel run={run} gate={gate} findings={findings} viewer={viewer} now={now} />)

    const settled = await screen.findByTestId('dispute-settled-F5')
    expect(settled).toHaveTextContent('Settled: dismissed')
    expect(settled).toHaveTextContent('mcoder')
    expect(within(screen.getByTestId('dispute-finding-F5')).queryByRole('radio')).toBeNull()
    expect(within(screen.getByTestId('dispute-finding-F10')).getAllByRole('radio')).toHaveLength(3)
    expect(screen.getByTestId('disputed-finding-settled-F5')).toHaveTextContent('settled: dismissed by mcoder')
  })

  it('reads a finding the gate still lists but that is no longer disputed as settled, before the server marks it', async () => {
    const { run, gate, findings } = await disputeGate([reason('F5'), reason('F10')], { F5: 'Disputed', F10: 'Accepted' })
    renderWithProviders(<GatePanel run={run} gate={gate} findings={findings} viewer={viewer} now={now} />)

    expect(await screen.findByTestId('dispute-settled-F10')).toHaveTextContent('Settled: accepted')
    expect(within(screen.getByTestId('dispute-finding-F5')).getAllByRole('radio')).toHaveLength(3)
  })

  it('says which side each choice agrees with', async () => {
    const { run, gate, findings } = await disputeGate([reason('F10')], { F10: 'Disputed' })
    renderWithProviders(<GatePanel run={run} gate={gate} findings={findings} viewer={viewer} now={now} />)

    expect(await screen.findByText('Agree with the author: dismiss the finding')).toBeInTheDocument()
    expect(screen.getByText('Agree with the review: keep the finding open')).toBeInTheDocument()
    expect(screen.getByText('Leave undecided: close this gate')).toBeInTheDocument()
    expect(screen.getByText('The finding stays disputed; Antiphon does not ask about this dispute again.')).toBeInTheDocument()
    expect(screen.queryByText('Close the item')).toBeNull()
  })

  it('sends a decision per finding when they are decided opposite ways', async () => {
    forceReviewApiMode('http')
    const { run, gate, findings } = await disputeGate([reason('F5'), reason('F10')], { F5: 'Disputed', F10: 'Disputed' })
    const sent: GateDecisionRequest[] = []
    server.use(
      http.post('/api/review-gates/:id/decision', async ({ request }) => {
        sent.push((await request.json()) as GateDecisionRequest)
        return HttpResponse.json(run)
      }),
    )
    const user = userEvent.setup()
    renderWithProviders(<GatePanel run={run} gate={gate} findings={findings} viewer={viewer} now={now} />)

    const decide = await screen.findByTestId('review-gate-decide')
    expect(decide).toBeDisabled()
    await user.click(within(screen.getByTestId('dispute-finding-F5')).getByLabelText('Dismiss'))
    expect(decide).toBeDisabled()
    expect(decide).toHaveTextContent('Pick a decision for every finding')
    await user.click(within(screen.getByTestId('dispute-finding-F10')).getByLabelText('Keep open'))
    expect(decide).toHaveTextContent('Decide 2 findings')
    await user.click(decide)

    await waitFor(() => expect(sent).toHaveLength(1))
    expect(sent[0].findings).toEqual({ F5: 'Approve', F10: 'AnotherRound' })
  })

  it('applies one decision to every finding still disputed', async () => {
    forceReviewApiMode('http')
    const { run, gate, findings } = await disputeGate([reason('F5'), reason('F10')], { F5: 'Disputed', F10: 'Disputed' })
    const sent: GateDecisionRequest[] = []
    server.use(
      http.post('/api/review-gates/:id/decision', async ({ request }) => {
        sent.push((await request.json()) as GateDecisionRequest)
        return HttpResponse.json(run)
      }),
    )
    const user = userEvent.setup()
    renderWithProviders(<GatePanel run={run} gate={gate} findings={findings} viewer={viewer} now={now} />)

    expect(await screen.findByText('Apply to all')).toBeInTheDocument()
    await user.click(screen.getByLabelText('Leave undecided: close this gate'))
    expect(within(screen.getByTestId('dispute-finding-F5')).getByLabelText('Undecided')).toBeChecked()
    await user.click(screen.getByTestId('review-gate-decide'))

    await waitFor(() => expect(sent).toHaveLength(1))
    expect(sent[0]).toMatchObject({ decision: 'Close', findings: { F5: 'Close', F10: 'Close' } })
  })

  it('names a decided gate decided finding by finding, and one closed because everything on it was settled as superseded', async () => {
    const decided = await disputeGate(
      [reason('F5', { settled: 'upheld', settledBy: 'hmartin' }), reason('F10', { settled: 'kept', settledBy: 'hmartin' })],
      { F5: 'Dismissed', F10: 'Open' },
      { status: 'Done', decision: 'Approve', decidedBy: 'hmartin', decidedAt: '2026-12-17T17:55:00Z' },
    )
    const { unmount } = renderWithProviders(<GatePanel run={decided.run} gate={decided.gate} findings={decided.findings} viewer={viewer} now={now} />)
    expect(within(await screen.findByTestId('review-gate-decided')).getByText('Decided finding by finding')).toBeInTheDocument()
    expect(screen.getByTestId('dispute-settled-F5')).toHaveTextContent('dismissed on this gate (agreed with the author)')
    unmount()

    const superseded = await disputeGate([reason('F5', { settled: 'dismissed', settledBy: 'mcoder' })], { F5: 'Dismissed' }, {
      status: 'Done',
      decidedAt: '2026-12-17T17:55:00Z',
      reasons: ['F5 ...', 'superseded: every disputed finding on it was settled'],
    })
    renderWithProviders(<GatePanel run={superseded.run} gate={superseded.gate} findings={superseded.findings} viewer={viewer} now={now} />)
    expect(within(await screen.findByTestId('review-gate-decided')).getByText('Superseded: every finding on it was settled')).toBeInTheDocument()
  })
})

describe('CARD-2599 disputed findings gate', () => {
  it('C2599_uniform_overrides_replace_the_bulk_choice', async () => {
    forceReviewApiMode('http')
    const { run, gate, findings } = await disputeGate([reason('F5'), reason('F10')], { F5: 'Disputed', F10: 'Disputed' })
    const sent: { id: string; body: GateDecisionRequest }[] = []
    server.use(
      http.post('/api/review-gates/:id/decision', async ({ params, request }) => {
        sent.push({ id: String(params.id), body: (await request.json()) as GateDecisionRequest })
        return HttpResponse.json(run)
      }),
    )
    const dismiss = 'Agree with the author: dismiss the finding'
    const keep = 'Agree with the review: keep the finding open'
    const user = userEvent.setup()
    const show = vi.spyOn(notifications, 'show').mockReturnValue('recorded')
    try {
      const { rerender } = renderWithProviders(<GatePanel run={run} gate={gate} findings={findings} viewer={viewer} now={now} />)
      await user.click(await screen.findByLabelText(dismiss))
      const radios = ['F5', 'F10'].map((key) => within(screen.getByTestId(`dispute-finding-${key}`)).getByLabelText('Keep open'))
      for (const radio of radios) await user.click(radio)
      for (const radio of radios) expect(radio).toBeChecked()
      const button = screen.getByTestId('review-gate-decide')
      expect(button).toHaveTextContent(keep)
      await user.click(button)
      await waitFor(() => expect(sent).toHaveLength(1))
      expect(sent[0].id).toBe(gate.id)
      expect(sent[0].body.decision).toBe('AnotherRound')
      expect(sent[0].body.findings).toEqual({ F5: 'AnotherRound', F10: 'AnotherRound' })
      await waitFor(() => expect(show).toHaveBeenCalledWith(expect.objectContaining({ title: `${keep}: recorded` })))

      const done = await disputeGate(
        [reason('F5', { settled: 'kept' }), reason('F10', { settled: 'kept' })],
        { F5: 'Open', F10: 'Open' },
        { status: 'Done', decision: 'Approve', decidedBy: viewer.login, decidedAt: '2026-12-17T17:55:00Z' },
      )
      rerender(<GatePanel {...done} viewer={viewer} now={now} />)
      expect(within(screen.getByTestId('review-gate-decided')).getByText(keep)).toBeInTheDocument()
      const legacy = { ...done.gate, reasonDetails: [reason('F5'), reason('F10')] }
      rerender(<GatePanel {...done} gate={legacy} viewer={viewer} now={now} />)
      expect(within(screen.getByTestId('review-gate-decided')).getByText(dismiss)).toBeInTheDocument()
    } finally {
      show.mockRestore()
    }
  })

  it('C2599_live_status_preserves_settlement_history', async () => {
    const history = { settled: 'accepted', settledBy: 'lee', settledAt: '2026-12-17T17:50:00Z' }
    const { run, gate, findings } = await disputeGate([reason('F5', history), reason('F10')], { F5: 'Open', F10: 'Disputed' })
    const { rerender } = renderWithProviders(<GatePanel run={run} gate={gate} findings={findings} viewer={viewer} now={now} />)
    const row = await screen.findByTestId('dispute-finding-F5')
    expect(row).toHaveTextContent(/\bopen\b/i)
    expect(row).toHaveTextContent('accepted')
    expect(row).toHaveTextContent('lee')
    expect(row).toHaveTextContent('10m ago')
    expect(within(row).queryAllByRole('radio')).toHaveLength(0)
    expect(within(screen.getByTestId('dispute-finding-F10')).getAllByRole('radio')).toHaveLength(3)

    const disputed = findings.map((f) => ({ ...f, status: 'Disputed' as const }))
    rerender(<GatePanel run={run} gate={gate} findings={disputed} viewer={viewer} now={now} />)
    const again = screen.getByTestId('dispute-finding-F5')
    expect(again).toHaveTextContent(/\bdisputed\b/i)
    expect(again).toHaveTextContent('accepted')
    expect(again).toHaveTextContent('lee')
    expect(again).toHaveTextContent('10m ago')
    expect(within(again).queryAllByRole('radio')).toHaveLength(0)
    const pushed: ReviewGateDto = {
      ...gate, status: 'Done', decision: null, decidedAt: '2026-12-17T17:55:00Z',
      reasons: [...gate.reasons, 'superseded: a push moved the head to ccccccc'],
    }
    rerender(<GatePanel run={run} gate={pushed} findings={disputed} viewer={viewer} now={now} />)
    const heading = screen.getByTestId('review-gate-decided')
    expect(heading).toBeInTheDocument()
    expect(heading).not.toHaveTextContent('every finding on it was settled')
    expect(screen.queryAllByRole('radio')).toHaveLength(0)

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
})
