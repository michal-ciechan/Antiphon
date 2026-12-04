import { HttpResponse, http } from 'msw'
import { afterEach, beforeEach, describe, expect, test } from 'vitest'
import type { DryRunBulkPublishDto, DryRunPublishItemDto } from '../../../api/reviewEngine'
import { renderWithProviders, screen, settleQueries, userEvent, within } from '../../../test/utils'
import { server } from '../../../test/mocks/server'
import { forceReviewApiMode } from '../reviewApi'
import { bulkPublishSummary } from './bulkPublishSummary'
import { PublishDryRunsModal } from './PublishDryRunsModal'

// GitHub #145 item 2: the Review Runs page previews, then publishes, every unposted dry run the filters pick.
const item = (runId: string, prNumber: number, result: DryRunPublishItemDto['result'], detail: string | null = null): DryRunPublishItemDto => ({
  runId,
  repo: 'acme/widgets',
  prNumber,
  title: `PR ${prNumber}`,
  headSha: 'a'.repeat(40),
  startedAt: '2026-12-04T10:00:00Z',
  outcome: 'findings',
  openFindings: 1,
  writes: ['review with 1 inline comments'],
  result,
  detail,
})

function report(preview: boolean, items: DryRunPublishItemDto[]): DryRunBulkPublishDto {
  const count = (r: string) => items.filter((i) => i.result === r).length
  return {
    preview, approve: false, items, wouldPublish: count('would-publish'), published: count('published'), skippedStale: count('skipped-stale'),
    skippedClosed: count('skipped-closed'), skippedOther: 0, failed: count('failed'), truncated: false,
  }
}

/** Answers previews and publishes, and records each request's query. */
function serveBulk() {
  const queries: Record<string, string>[] = []
  server.use(
    http.post('/api/review-runs/publish-dry-runs', ({ request }) => {
      const query = Object.fromEntries(new URL(request.url).searchParams.entries())
      queries.push(query)
      return query.preview === 'true'
        ? HttpResponse.json(report(true, [item('run-1', 41, 'would-publish'), item('run-2', 42, 'skipped-stale', 'PR moved since this dry run (now at bbbbbbb)')]))
        : HttpResponse.json(report(false, [item('run-1', 41, 'published', 'posted review'), item('run-2', 42, 'skipped-stale', 'PR moved since this dry run (now at bbbbbbb)')]))
    }),
  )
  return queries
}

beforeEach(() => forceReviewApiMode('http'))
afterEach(() => forceReviewApiMode(null))

describe('GH145 bulk publish of dry runs', () => {
  test('GH145_summary_counts_each_result', () => {
    expect(bulkPublishSummary(report(true, [item('a', 1, 'would-publish'), item('b', 2, 'skipped-closed')]))).toBe('1 would publish · 1 PR closed')
    expect(bulkPublishSummary(report(false, [item('a', 1, 'published'), item('b', 2, 'failed')]))).toBe('1 published · 1 failed')
  })

  test('GH145_preview_lists_then_publish_posts_with_the_same_filters', async () => {
    const queries = serveBulk()
    const { queryClient } = renderWithProviders(<PublishDryRunsModal opened onClose={() => {}} repos={['acme/widgets']} repo="acme/widgets" />)
    const user = userEvent.setup()

    expect(screen.getByTestId('publish-dry-runs-submit')).toBeDisabled()
    await user.click(screen.getByRole('radio', { name: 'Only with findings' }))
    await user.click(screen.getByTestId('publish-dry-runs-preview'))
    await settleQueries(queryClient)

    expect(queries).toEqual([{ repo: 'acme/widgets', outcome: 'findings', preview: 'true' }])
    const preview = screen.getByTestId('publish-dry-runs-report')
    expect(within(preview).getByText('would publish')).toBeInTheDocument()
    expect(within(preview).getByText('PR moved')).toBeInTheDocument()
    expect(within(preview).getByText('PR moved since this dry run (now at bbbbbbb)')).toBeInTheDocument()

    await user.click(screen.getByTestId('publish-dry-runs-submit'))
    await settleQueries(queryClient)

    expect(queries[1]).toEqual({ repo: 'acme/widgets', outcome: 'findings' })
    expect(screen.getByTestId('publish-dry-runs-summary')).toHaveTextContent('1 published · 1 PR moved')
  })

  test('GH145_changing_a_filter_drops_the_preview_and_approve_is_sent', async () => {
    const queries = serveBulk()
    const { queryClient } = renderWithProviders(<PublishDryRunsModal opened onClose={() => {}} repos={['acme/widgets']} repo={null} />)
    const user = userEvent.setup()

    await user.click(screen.getByTestId('publish-dry-runs-preview'))
    await settleQueries(queryClient)
    expect(screen.getByTestId('publish-dry-runs-submit')).toBeEnabled()

    await user.click(screen.getByTestId('publish-dry-runs-approve'))
    expect(screen.getByTestId('publish-dry-runs-submit')).toBeDisabled()
    expect(screen.queryByTestId('publish-dry-runs-report')).not.toBeInTheDocument()

    await user.click(screen.getByTestId('publish-dry-runs-preview'))
    await settleQueries(queryClient)
    await user.click(screen.getByTestId('publish-dry-runs-submit'))
    await settleQueries(queryClient)

    expect(queries.map((q) => q.approve ?? null)).toEqual([null, 'true', 'true'])
    expect(queries[2].preview).toBeUndefined()
  })
})
