import { describe, expect, it } from 'vitest'
import type { ReviewRunChecksDto, ReviewViewerDto } from '../../../api/reviewEngine'
import { renderWithProviders, screen, within } from '../../../test/utils'
import { createFakeReviewApi } from '../fake/fakeReviewApi'
import { GatePanel } from './GatePanel'

// GitHub #300: a run at a person's gate reads its required checks without waiting on them; the gate panel shows where CI stands.
const now = Date.parse('2026-12-16T09:00:00Z')
const fake = createFakeReviewApi({ latencyMs: 0, now: () => now })
const viewer: ReviewViewerDto = { login: 'hmartin', displayName: null, teams: ['payments-core'] }

async function gatedRun(checks: ReviewRunChecksDto | null) {
  const listed = (await fake.listRuns({})).items.find((r) => r.status === 'AtGate')!
  const run = await fake.getRun(listed.id)
  const gate = run.gates.find((g) => g.status !== 'Done')!
  return { run: { ...run, checks }, gate }
}

describe('GH300 gate panel checks', () => {
  it('lists the required checks with their state while the gate is open', async () => {
    const { run, gate } = await gatedRun({
      headSha: 'h',
      state: 'failed',
      passed: 1,
      total: 2,
      summary: 'CI: 1/2 passed, lint failed',
      readAt: '2026-12-16T08:58:00Z',
      checks: [
        { name: 'build', state: 'passed', url: 'https://ci.example/build' },
        { name: 'lint', state: 'failed', url: null },
      ],
    })
    renderWithProviders(<GatePanel run={run} gate={gate} findings={[]} viewer={viewer} now={now} />)

    const panel = await screen.findByTestId('review-gate-checks')
    expect(within(panel).getByText('Required checks: CI: 1/2 passed, lint failed')).toBeInTheDocument()
    expect(within(panel).getAllByTestId('review-run-health-check').map((c) => c.getAttribute('data-state'))).toEqual(['passed', 'failed'])
    expect(within(panel).getByRole('link', { name: 'build' })).toHaveAttribute('href', 'https://ci.example/build')
  })

  it('says when the checks were not read on the head yet', async () => {
    const { run, gate } = await gatedRun(null)
    renderWithProviders(<GatePanel run={run} gate={gate} findings={[]} viewer={viewer} now={now} />)

    expect(within(await screen.findByTestId('review-gate-checks')).getByText('Required checks: not read on this head yet')).toBeInTheDocument()
  })
})
