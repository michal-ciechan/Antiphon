import { describe, expect, it } from 'vitest'
import type { ReviewRunChecksDto, ReviewRunDetailDto } from '../../../api/reviewEngine'
import { renderWithProviders, screen, within } from '../../../test/utils'
import { createFakeReviewApi } from '../fake/fakeReviewApi'
import { runIdFor } from '../fake/seed'
import { RunHeader } from './RunHeader'

// GitHub #337: while a run waits for CI (or watches it after a watch approval) the run page shows each awaited check with the code host's
// description, so "requires 2 approvals (1 so far)" is visible without opening the code host.
const now = Date.parse('2026-12-17T12:00:00Z')
const fake = createFakeReviewApi({ latencyMs: 0, now: () => now })

const pending: ReviewRunChecksDto = {
  headSha: 'h',
  state: 'pending',
  passed: 1,
  total: 2,
  summary: 'Waiting on CI: approval-bot/bot-review',
  readAt: '2026-12-17T11:59:00Z',
  checks: [
    { name: 'build', state: 'passed', url: null },
    {
      name: 'approval-bot/bot-review',
      state: 'pending',
      url: 'https://bot.example/pr/7',
      description: 'Bot PR by renovate requires 2 approvals (1 so far)',
      waitsForApprovals: true,
    },
  ],
}

async function runWith(status: ReviewRunDetailDto['status'], checks: ReviewRunChecksDto): Promise<ReviewRunDetailDto> {
  return { ...(await fake.getRun(runIdFor(612))), status, checks }
}

describe('GH337 run page checks', () => {
  it('GH337_a_run_awaiting_checks_shows_each_pending_checks_description', async () => {
    renderWithProviders(<RunHeader run={await runWith('AwaitingChecks', pending)} now={now} onRefresh={() => {}} refreshing={false} />)

    const panel = screen.getByTestId('review-run-checks-panel')
    expect(within(panel).getByText('Required checks: Waiting on CI: approval-bot/bot-review')).toBeInTheDocument()
    expect(within(panel).getByTestId('review-run-health-check-description')).toHaveTextContent('requires 2 approvals (1 so far)')
    expect(within(panel).getByTestId('review-run-health-check-approvals')).toBeInTheDocument()
  })

  it('GH337_a_watched_run_shows_its_unsettled_checks_and_a_settled_or_unwatched_one_does_not', async () => {
    const watched = { ...pending, watching: true }
    const { unmount } = renderWithProviders(<RunHeader run={await runWith('AtGate', watched)} now={now} onRefresh={() => {}} refreshing={false} />)
    expect(within(screen.getByTestId('review-run-checks-panel')).getByTestId('review-run-health-watching')).toBeInTheDocument()
    unmount()

    const passed: ReviewRunChecksDto = { ...watched, state: 'passed', passed: 2, summary: 'CI: 2/2 passed' }
    const second = renderWithProviders(<RunHeader run={await runWith('AtGate', passed)} now={now} onRefresh={() => {}} refreshing={false} />)
    expect(screen.queryByTestId('review-run-checks-panel')).toBeNull()
    second.unmount()

    renderWithProviders(<RunHeader run={await runWith('AtGate', pending)} now={now} onRefresh={() => {}} refreshing={false} />)
    expect(screen.queryByTestId('review-run-checks-panel')).toBeNull()
  })
})

// CARD-2537 D-1: the run header's code-host link takes the same checked URL as the reference, never the stored one as given.
describe('CARD-2537 run header host link', () => {
  it('C2537_run_header_host_link_takes_only_a_checked_url', async () => {
    const run = await fake.getRun(runIdFor(612))
    const detail = { ...run, subject: { ...run.subject, url: 'http://evil.example/x' } }
    renderWithProviders(<RunHeader run={detail} now={now} onRefresh={() => {}} refreshing={false} />)
    const github = 'https://github.com/lumen/payments-api/pull/612'
    expect(screen.getByRole('link', { name: 'lumen/payments-api#612' })).toHaveAttribute('href', github)
    const host = screen.getByRole('link', { name: detail.subject.host })
    expect(host).toHaveAttribute('href', github)
    expect(host).toHaveAttribute('rel', 'noopener noreferrer')
  })
})
