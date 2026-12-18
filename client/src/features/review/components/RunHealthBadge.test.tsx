import { describe, expect, it } from 'vitest'
import type { ReviewRunChecksDto, ReviewRunSummaryDto } from '../../../api/reviewEngine'
import { renderWithProviders, screen, userEvent, within } from '../../../test/utils'
import { createFakeReviewApi } from '../fake/fakeReviewApi'
import { RunHealthBadge } from './RunHealthBadge'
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
