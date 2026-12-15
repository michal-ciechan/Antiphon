import { HttpResponse, http } from 'msw'
import { afterEach, describe, expect, it } from 'vitest'
import type { ReviewRunSummaryDto } from '../../api/reviewEngine'
import { renderWithProviders, screen, settleQueries, userEvent, within } from '../../test/utils'
import { server } from '../../test/mocks/server'
import { createFakeReviewApi } from './fake/fakeReviewApi'
import { runIdFor } from './fake/seed'
import { ReviewQueuePage } from './ReviewQueuePage'
import { forceReviewApiMode } from './reviewApi'
import { RunHeader } from './run/RunHeader'
import { RunsBoard } from './runs/RunsBoard'
import { RunsTable } from './runs/RunsTable'
import { useReviewUiStore } from './useReviewUiStore'

// GitHub #286: the queue, the runs list and the run header link `repo#number` to the pull request; the row still opens the run.
const now = Date.parse('2026-11-30T12:00:00Z')
const fake = createFakeReviewApi({ latencyMs: 0, now: () => now })
const PR_URL = 'https://github.com/lumen/payments-api/pull/612'

async function run612(): Promise<ReviewRunSummaryDto> {
  const run = await fake.getRun(runIdFor(612))
  return { ...run, subject: { ...run.subject, url: PR_URL } }
}

function prLink(root: HTMLElement): HTMLElement {
  const link = within(root).getByRole('link', { name: 'payments-api#612' })
  link.addEventListener('click', (e) => e.preventDefault())
  return link
}

afterEach(() => {
  forceReviewApiMode(null)
  window.history.replaceState(null, '', '/')
})

describe('GH286 PR references on the review surfaces', () => {
  it('GH286_queue_row_links_the_pr_and_the_title_still_opens_the_run', async () => {
    forceReviewApiMode('http')
    const queue = await fake.getQueue('All')
    const items = queue.items.map((i) => (i.run.id === runIdFor(612) ? { ...i, run: { ...i.run, subject: { ...i.run.subject, url: PR_URL } } } : i))
    server.use(
      http.get('/api/review-me', () => HttpResponse.json({ login: 'asmith', displayName: 'A Smith', teams: ['payments-core'] })),
      http.get('/api/review-queue', () => HttpResponse.json({ ...queue, items })),
    )
    useReviewUiStore.getState().setQueueScope('All')
    const { queryClient } = renderWithProviders(<ReviewQueuePage />)
    await settleQueries(queryClient)
    const row = await screen.findByTestId(`review-queue-row-${runIdFor(612)}`)
    const link = prLink(row)
    expect(link).toHaveAttribute('href', PR_URL)
    expect(link).toHaveAttribute('target', '_blank')
    const title = within(row).getByRole('link', { name: (await run612()).subject.title })
    expect(title).toHaveAttribute('href', `/reviews/${runIdFor(612)}`)
  })

  it('GH286_runs_table_pr_link_is_separate_from_the_row_click', async () => {
    const run = await run612()
    renderWithProviders(<RunsTable runs={[run]} now={now} />)
    const user = userEvent.setup()
    const link = prLink(document.body)
    expect(link).toHaveAttribute('href', PR_URL)
    await user.click(link)
    expect(window.location.pathname).toBe('/')
    await user.click(screen.getByText(run.subject.headRef))
    expect(window.location.pathname).toBe(`/reviews/${run.id}`)
  })

  it('GH286_runs_board_card_links_the_pr_and_the_card_still_opens_the_run', async () => {
    const run = await run612()
    renderWithProviders(<RunsBoard runs={[run]} now={now} />)
    const user = userEvent.setup()
    const link = prLink(document.body)
    expect(link).toHaveAttribute('href', PR_URL)
    await user.click(link)
    expect(window.location.pathname).toBe('/')
    await user.click(screen.getByText(run.subject.title))
    expect(window.location.pathname).toBe(`/reviews/${run.id}`)
  })

  it('GH286_run_header_links_the_pr_with_a_hover_card', async () => {
    const run = { ...(await fake.getRun(runIdFor(612))) }
    const detail = { ...run, subject: { ...run.subject, url: PR_URL } }
    renderWithProviders(<RunHeader run={detail} now={now} onRefresh={() => {}} refreshing={false} />)
    const header = screen.getByTestId('review-run-header')
    const link = within(header).getByRole('link', { name: 'lumen/payments-api#612' })
    expect(link).toHaveAttribute('href', PR_URL)
    await userEvent.setup().hover(link)
    const card = await screen.findByTestId('pr-ref-card')
    expect(card).toHaveTextContent(detail.subject.title)
    expect(card).toHaveTextContent(`@${detail.subject.authorLogin}`)
    expect(card).toHaveTextContent(`${detail.subject.baseRef} ← ${detail.subject.headRef}`)
  })

  it('GH286_D1_run_header_host_link_takes_only_a_checked_url', async () => {
    const run = { ...(await fake.getRun(runIdFor(612))) }
    const detail = { ...run, subject: { ...run.subject, url: 'http://evil.example/x' } }
    renderWithProviders(<RunHeader run={detail} now={now} onRefresh={() => {}} refreshing={false} />)
    const header = screen.getByTestId('review-run-header')
    expect(within(header).getByRole('link', { name: 'lumen/payments-api#612' })).toHaveAttribute('href', PR_URL)
    expect(within(header).getByRole('link', { name: detail.subject.host })).toHaveAttribute('href', PR_URL)
  })
})
