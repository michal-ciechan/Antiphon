import { describe, expect, it } from 'vitest'
import type { ReviewGateDto, ReviewViewerDto } from '../../../api/reviewEngine'
import { renderWithProviders, screen } from '../../../test/utils'
import { createFakeReviewApi } from '../fake/fakeReviewApi'
import { runIdFor } from '../fake/seed'
import { GatePanel } from './GatePanel'

const now = Date.parse('2026-11-30T12:00:00Z')
const fake = createFakeReviewApi({ latencyMs: 0, now: () => now })
const title = 'The change adds, removes or rewires resources and needs a person'
const viewer: ReviewViewerDto = { login: 'ada', displayName: 'Ada', teams: [] }

function gate(checkReasons: ReviewGateDto['checkReasons']): ReviewGateDto {
  return {
    id: 'gate-1',
    runId: runIdFor(612),
    kind: 'ApprovalGate',
    status: 'Unassigned',
    teamKey: null,
    assigneeLogin: null,
    assigneeDisplayName: null,
    openedAt: '2026-11-30T11:00:00Z',
    decidedAt: null,
    decidedBy: null,
    decision: null,
    steerPrompt: null,
    reasons: ['check SOME_CHECK requires a human'],
    checkReasons,
    allowedDecisions: ['Approve', 'AnotherRound', 'Close'],
    viewerCanDecide: false,
    viewerCannotDecideReason: null,
    passes: [],
  }
}

describe('GatePanel check reasons', () => {
  it('shows the stored title beside the check link', async () => {
    const run = await fake.getRun(runIdFor(612))
    renderWithProviders(
      <GatePanel
        run={run}
        gate={gate([{ kind: 'check-requires-human', checkId: 'SOME_CHECK', title, severity: 'Major' }])}
        findings={[]}
        viewer={viewer}
        now={now}
      />,
    )
    expect(screen.getByTestId('check-link-SOME_CHECK').textContent).toContain(title)
  })

  it('keeps the id link and omits the title when checkReasons is absent', async () => {
    const run = await fake.getRun(runIdFor(612))
    renderWithProviders(<GatePanel run={run} gate={gate(undefined)} findings={[]} viewer={viewer} now={now} />)
    expect(screen.getByTestId('check-link-SOME_CHECK').textContent).toBe('SOME_CHECK')
    expect(screen.queryByText(title)).not.toBeInTheDocument()
  })
})
