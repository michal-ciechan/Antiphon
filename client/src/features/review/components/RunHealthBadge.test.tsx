import { http, HttpResponse } from 'msw'
import { describe, expect, it } from 'vitest'
import type { ReviewHostApprovalNote, ReviewOpenGateDto, ReviewRunChecksDto, ReviewRunSummaryDto } from '../../../api/reviewEngine'
import { server } from '../../../test/mocks/server'
import { renderWithProviders, screen, settleQueries, userEvent, within } from '../../../test/utils'
import { createFakeReviewApi } from '../fake/fakeReviewApi'
import { forceReviewApiMode } from '../reviewApi'
import { ReviewQueuePage } from '../ReviewQueuePage'
import { ChecksDetails, RunHealthBadge } from './RunHealthBadge'
import { healthParts } from './runHealth'

// GitHub #283: each row's open findings by severity, its required checks (GitHub #282) and an open human gate; clean only when both are green.
const fake = createFakeReviewApi({ latencyMs: 0, now: () => Date.parse('2026-12-15T12:00:00Z') })

async function aRun(overrides: Partial<ReviewRunSummaryDto>): Promise<ReviewRunSummaryDto> {
  const base = (await fake.listRuns({})).items[0]
  return {
    ...base,
    status: 'AwaitingChecks',
    openGate: null,
    openFindings: 0,
    openBlockers: 0,
    openMajors: 0,
    openMinors: 0,
    openNits: 0,
    openBelowBar: 0,
    openAdvice: 0,
    checks: null,
    clean: false,
    ...overrides,
  }
}

const checks = (state: ReviewRunChecksDto['state'], lines: ReviewRunChecksDto['checks']): ReviewRunChecksDto => ({
  headSha: 'h',
  state,
  passed: lines.filter((c) => c.state === 'passed').length,
  total: lines.length,
  summary: `CI: ${lines.filter((c) => c.state === 'passed').length}/${lines.length} passed`,
  readAt: '2026-12-15T12:00:00Z',
  checks: lines,
})

describe('CARD-2596 run health', () => {
  const reviewedSha = 'b'.repeat(40)

  it('C2596_open_gate_names_the_GitHub_approver', async () => {
    const gate: ReviewOpenGateDto = {
      id: 'newest', kind: 'ApprovalGate', nodeId: 'human-approve', title: 'Approval gate', assignee: null, openedAt: '2026-12-15T11:00:00Z',
    }
    const note: ReviewHostApprovalNote = {
      login: 'lee', reviewId: '721', action: 'flagged', commitSha: 'a'.repeat(40), reviewedHead: reviewedSha, commitsSince: 2,
      submittedAt: '2026-12-15T10:00:00Z', seenAt: '2026-12-15T11:00:00Z',
    }
    const openGate = { ...gate, hostApproval: note }
    const base = await aRun({ status: 'AtGate' })
    const run = { ...base, subject: { ...base.subject, authorLogin: 'dana', headSha: reviewedSha }, openGate }
    const { rerender, unmount } = renderWithProviders(<RunHealthBadge run={run} />)
    const gateBadge = () => screen.getByTestId('review-run-health-gate')
    expect(gateBadge()).toHaveTextContent('GitHub approval by @lee at aaaaaaa · gate open')
    expect(gateBadge()).toBeVisible()
    expect(gateBadge()).not.toHaveTextContent('bbbbbbb')
    expect(healthParts(run)).toMatchObject([{ key: 'gate', color: 'pink' }])

    const dismissed = { ...gate, hostApproval: { ...note, dismissedAt: '2026-12-15T11:30:00Z' } }
    const noNote = { ...gate, hostApproval: null }
    for (const inactive of [dismissed, gate, noNote]) {
      rerender(<RunHealthBadge run={{ ...run, openGate: inactive }} />)
      expect(gateBadge().textContent).toBe('👤 needs approval')
    }
    const noCommit = { ...gate, hostApproval: { ...note, commitSha: null } }
    rerender(<RunHealthBadge run={{ ...run, openGate: noCommit }} />)
    expect(gateBadge().textContent).toBe('👤 GitHub approval by @lee · gate open')
    const queueProps = { run, showHostApproval: false }
    rerender(<RunHealthBadge {...queueProps} />)
    expect(gateBadge().textContent).toBe('👤 needs approval')
    unmount()

    // The queue item can be for a different gate than the run's newest open gate.
    const item = (await fake.getQueue('All')).items[0]
    const queueRun = { ...run, id: item.run.id }
    const queueGate = { ...item.gate, id: 'queue', hostApproval: { ...note, login: 'sam', reviewId: '722' } }
    server.use(
      http.get('/api/review-me', () => HttpResponse.json({ login: 'viewer', displayName: null, teams: [] })),
      http.get('/api/review-queue', () => HttpResponse.json({ items: [{ ...item, run: queueRun, gate: queueGate }], total: 1 })),
      http.get('/api/review-queue-sections', () => HttpResponse.json({ sections: [], state: {} })),
      http.get('/api/review-queue-filters', () => HttpResponse.json({ filters: [], saved: [], on: {}, qualifiers: [] })),
    )
    forceReviewApiMode('http')
    try {
      const page = renderWithProviders(<ReviewQueuePage />)
      await settleQueries(page.queryClient)
      const row = screen.getByTestId(`review-queue-row-${queueRun.id}`)
      expect(within(row).getByTestId('review-run-health-gate').textContent).toBe('👤 needs approval')
      expect(within(row).getByTestId('review-gate-host-approval')).toHaveTextContent('@sam')
      expect(row).not.toHaveTextContent('@lee')
      page.unmount()
    } finally {
      forceReviewApiMode(null)
    }
  })

  it('C2596_check_details_keep_both_heads_after_recovery', async () => {
    const latestSha = 'c'.repeat(40)
    const reviewed = {
      ...checks('passed', [{ name: 'build', state: 'passed', url: 'https://ci.example/b', description: 'Reviewed OK' }]),
      headSha: reviewedSha, watching: true,
    }
    const latest = {
      ...checks('failed', [{ name: 'build', state: 'failed', url: 'https://ci.example/c', description: 'Latest failed' }]),
      headSha: latestSha, summary: 'CI: 0/1 passed, build failed',
    }
    const recovered = { ...reviewed, latest }
    const { rerender } = renderWithProviders(<ChecksDetails checks={recovered} />)
    expect(screen.getAllByRole('link', { name: 'build' })).toHaveLength(2)
    const blocks = screen.getAllByRole('group')
    expect(blocks).toHaveLength(2)
    const first = within(blocks[0])
    const second = within(blocks[1])
    expect(first.getByText('Reviewed bbbbbbb · CI: 1/1 passed')).toBeVisible()
    expect(second.getByText('Latest ccccccc · CI: 0/1 passed, build failed')).toBeVisible()
    expect(first.getByRole('link', { name: 'build' })).toHaveAttribute('href', 'https://ci.example/b')
    expect(second.getByRole('link', { name: 'build' })).toHaveAttribute('href', 'https://ci.example/c')
    expect(first.getByTestId('review-run-health-check')).toHaveAttribute('data-state', 'passed')
    expect(second.getByTestId('review-run-health-check')).toHaveAttribute('data-state', 'failed')
    expect(first.getByTestId('review-run-health-check-description')).toHaveTextContent('Reviewed OK')
    expect(second.getByTestId('review-run-health-check-description')).toHaveTextContent('Latest failed')
    expect(first.getByTestId('review-run-health-watching')).toBeVisible()
    expect(second.queryByTestId('review-run-health-watching')).toBeNull()

    const base = await aRun({ clean: true, behindHeadSha: latestSha, checks: recovered })
    const run = { ...base, subject: { ...base.subject, headSha: reviewedSha } }
    expect(healthParts(run).map((p) => p.key)).toEqual(['clean'])
    expect(healthParts(run).map((p) => p.label)).toEqual(['✅ clean'])

    const unknown = {
      ...checks('pending', []), headSha: reviewedSha, unknown: true, summary: 'CI unknown: cannot read the required checks (HTTP 404)',
      latest: { ...checks('passed', [{ name: 'build', state: 'passed', url: 'https://ci.example/c' }]), headSha: latestSha },
    }
    rerender(<ChecksDetails checks={unknown} />)
    const oldHead = within(screen.getByRole('group', { name: 'Reviewed bbbbbbb' }))
    const newHead = within(screen.getByRole('group', { name: 'Latest ccccccc' }))
    expect(oldHead.getByText(/Reviewed bbbbbbb · CI unknown: .*HTTP 404/)).toBeVisible()
    expect(oldHead.queryByTestId('review-run-health-check')).toBeNull()
    expect(newHead.queryByText(/404/)).toBeNull()
    expect(newHead.getByText('Latest ccccccc · CI: 1/1 passed')).toBeVisible()
    expect(newHead.getByRole('link', { name: 'build' })).toHaveAttribute('href', 'https://ci.example/c')
    expect(newHead.getByTestId('review-run-health-check')).toHaveAttribute('data-state', 'passed')
    expect(healthParts({ ...run, checks: unknown }).map((p) => p.label)).toEqual([
      '✅ clean', '❔ reviewed head: CI unknown · latest head: ✅ CI 1/1 passed',
    ])

    rerender(<ChecksDetails checks={reviewed} />)
    expect(screen.getByText('Required checks: CI: 1/1 passed')).toBeVisible()
    expect(screen.getByRole('link', { name: 'build' })).toHaveAttribute('href', 'https://ci.example/b')
    expect(screen.queryByText(/Latest/)).toBeNull()
    rerender(<ChecksDetails checks={null} />)
    expect(screen.getByText('Required checks: not read on this head yet')).toBeVisible()
  })
})

describe('GH333 checks that could not be read', () => {
  it('GH333_ci_unknown_has_its_own_segment_and_a_behind_run_shows_the_latest_heads_checks_beside_it', async () => {
    const unknown: ReviewRunChecksDto = {
      ...checks('pending', []),
      summary: 'CI unknown: cannot read the required checks (HTTP 404)',
      unknown: true,
    }
    expect(healthParts(await aRun({ checks: unknown })).map((p) => p.label)).toEqual(['❔ CI unknown'])
    const passed = { ...checks('passed', [{ name: 'build', state: 'passed', url: null }, { name: 'lint', state: 'passed', url: null }]), headSha: 'latest' }
    expect(healthParts(await aRun({ checks: { ...unknown, latest: passed }, behindHeadSha: 'latest' })).map((p) => p.label)).toEqual([
      '❔ reviewed head: CI unknown · latest head: ✅ CI 2/2 passed',
    ])
    const red = { ...checks('failed', [{ name: 'lint', state: 'failed', url: null }]), headSha: 'latest' }
    expect(healthParts(await aRun({ checks: { ...unknown, latest: red }, behindHeadSha: 'latest' })).map((p) => p.label)).toEqual([
      '❔ reviewed head: CI unknown · latest head: 🔴 CI failed: lint',
    ])
  })
})

describe('GH283 run health badge', () => {
  it('GH283_findings_by_severity_checks_state_and_a_human_gate_each_get_a_segment', async () => {
    expect(healthParts(await aRun({ clean: true, checks: checks('passed', [{ name: 'build', state: 'passed', url: null }]) })).map((p) => p.label)).toEqual([
      '✅ clean',
    ])
    expect(healthParts(await aRun({ openFindings: 3, openBlockers: 1, openMajors: 2 })).map((p) => p.label)).toEqual(['❌ 1 blocker · 2 major'])
    expect(
      healthParts(
        await aRun({
          openFindings: 2,
          openMinors: 2,
          openBelowBar: 2,
          checks: checks('pending', [
            { name: 'build', state: 'passed', url: null },
            { name: 'lint', state: 'pending', url: null },
            { name: 'e2e', state: 'expected', url: null },
          ]),
        }),
      ).map((p) => p.label),
    ).toEqual(['⏳ CI running (1/3)'])
    const failed = checks('failed', [
      { name: 'build', state: 'failed', url: 'https://ci.example/build' },
      { name: 'lint', state: 'passed', url: null },
    ])
    expect(healthParts(await aRun({ openFindings: 1, openMajors: 1, checks: failed })).map((p) => p.label)).toEqual(['⚠️ 1 major', '🔴 CI failed: build'])
    const base = await aRun({})
    expect(healthParts({ ...base, status: 'AtGate', openGate: { ...(base.openGate ?? {}), id: 'g', kind: 'ApprovalGate', nodeId: 'human-approve', title: 'Approval gate', assignee: null, openedAt: '2026-12-15T11:00:00Z' } } as ReviewRunSummaryDto).map((p) => p.key)).toEqual(['gate'])
  })

  it('GH283_the_hover_card_lists_each_required_check_linked_to_the_code_host', async () => {
    const run = await aRun({
      checks: checks('failed', [
        { name: 'build', state: 'failed', url: 'https://ci.example/build/7' },
        { name: 'lint', state: 'passed', url: null },
      ]),
    })
    renderWithProviders(<RunHealthBadge run={run} />)

    await userEvent.setup().hover(screen.getByTestId('review-run-health'))

    const card = await screen.findByTestId('review-run-health-card')
    expect(within(card).getByRole('link', { name: 'build' })).toHaveAttribute('href', 'https://ci.example/build/7')
    expect(within(card).getAllByTestId('review-run-health-check').map((c) => c.dataset.state)).toEqual(['failed', 'passed'])
  })
})

describe('GH337 watched checks and check descriptions', () => {
  it('GH337_a_watched_run_says_its_checks_are_read_after_the_approval', async () => {
    const running = { ...checks('pending', [{ name: 'build', state: 'pending', url: null }]), watching: true }
    expect(healthParts(await aRun({ status: 'AtGate', checks: running })).map((p) => p.label)).toEqual(['⏳ CI running after approval (0/1)'])
    const red = { ...checks('failed', [{ name: 'build', state: 'failed', url: null }]), watching: true }
    const run = await aRun({ status: 'AtGate', checks: red })
    renderWithProviders(<RunHealthBadge run={run} />)

    const badge = screen.getByTestId('review-run-health')
    await userEvent.setup().hover(badge)
    const card = await screen.findByTestId('review-run-health-card')
    expect([badge.textContent, within(card).getByTestId('review-run-health-watching').textContent]).toEqual([
      '🔴 CI failed (watch): build',
      'Watching CI on the approved head',
    ])
  })

  it('GH337_the_hover_card_shows_each_checks_description_and_calls_out_one_that_waits_for_approvals', async () => {
    const run = await aRun({
      checks: checks('pending', [
        { name: 'build', state: 'passed', url: null, description: 'Build succeeded' },
        {
          name: 'approval-bot/bot-review',
          state: 'pending',
          url: null,
          description: 'Bot PR by renovate requires 2 approvals (1 so far)',
          waitsForApprovals: true,
        },
      ]),
    })
    renderWithProviders(<RunHealthBadge run={run} />)

    await userEvent.setup().hover(screen.getByTestId('review-run-health'))

    const card = await screen.findByTestId('review-run-health-card')
    expect(within(card).getAllByTestId('review-run-health-check-description').map((d) => d.textContent)).toEqual([
      ' · Build succeeded',
      ' · Bot PR by renovate requires 2 approvals (1 so far)',
    ])
    expect(within(card).getAllByTestId('review-run-health-check-approvals')).toHaveLength(1)
    expect(within(card).queryByTestId('review-run-health-watching')).toBeNull()
  })
})
