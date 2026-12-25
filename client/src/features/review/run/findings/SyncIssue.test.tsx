import { HttpResponse, http } from 'msw'
import { afterEach, beforeEach, expect, test } from 'vitest'
import type { ReviewFindingDto, ReviewSyncIssueDto } from '../../../../api/reviewEngine'
import { renderWithProviders, screen, settleQueries, userEvent, waitFor } from '../../../../test/utils'
import { server } from '../../../../test/mocks/server'
import { SyncBadge } from '../../components/ReviewBadges'
import { createSeed } from '../../fake/seed'
import { forceReviewApiMode } from '../../reviewApi'
import { FindingDetail } from './FindingDetail'

// GitHub #363: a failed sync names the operation and the reason, and Retry now calls the retry route.
const now = Date.parse('2026-12-21T12:00:00Z')
const seed = createSeed(now)
const run = seed.runs.find((r) => r.subject.host === 'GitHub')!
const base = seed.findings.find((f) => f.runId === run.id)!

const permission = 'GitHub GraphQL: reviewer-bot does not have the correct permissions to execute ResolveReviewThread'

function issue(over: Partial<ReviewSyncIssueDto>): ReviewSyncIssueDto {
  return { operation: 'reply', kind: 'NotFound', message: 'Not Found', attempts: 1, attemptedAt: '2026-12-21T11:00:00Z', nextAttemptAt: null, ...over }
}

function finding(over: Partial<ReviewFindingDto>): ReviewFindingDto {
  return { ...base, id: 'id-F1', key: 'F1', posted: true, syncState: 'Failed', syncIssue: null, ...over }
}

function renderDetail(f: ReviewFindingDto) {
  return renderWithProviders(
    <FindingDetail finding={f} subject={run.subject} draft={undefined} onDraft={() => {}} actorName="A Smith" isAuthor={false} now={now} />,
  )
}

beforeEach(() => forceReviewApiMode('http'))
afterEach(() => forceReviewApiMode(null))

test('GH363_sync_failed_tooltip_shows_the_operation_and_the_reason', async () => {
  renderWithProviders(<SyncBadge state="Failed" issue={issue({ operation: 'reply', kind: 'InvalidRequest', message: 'Validation Failed' })} />)
  await userEvent.hover(screen.getByText('sync failed'))
  const tip = await screen.findByText(/Reply not posted: Validation Failed/)
  expect(tip).toHaveTextContent('InvalidRequest')
  expect(tip).toHaveTextContent('1 attempt')
  expect(tip).toHaveTextContent('last tried')
  expect(tip).not.toHaveTextContent('Refresh retries')
})

test('GH363_sync_failed_tooltip_without_an_issue_does_not_promise_refresh_retries', async () => {
  renderWithProviders(<SyncBadge state="Failed" />)
  await userEvent.hover(screen.getByText('sync failed'))
  const tip = await screen.findByText(/use Retry now on the finding/)
  expect(tip).not.toHaveTextContent('Refresh retries')
})

test('GH363_resolve_failure_tooltip_says_the_reply_posted_and_names_the_fix', async () => {
  renderWithProviders(<SyncBadge state="Failed" issue={issue({ operation: 'resolve', kind: 'Rejected', message: permission })} />)
  await userEvent.hover(screen.getByText('sync failed'))
  const tip = await screen.findByText(/Reply posted; the thread could not be resolved:/)
  expect(tip).toHaveTextContent(permission)
  expect(tip).toHaveTextContent('Grant the reviewer account write access to this repository.')
})

test('GH363_detail_alert_shows_a_reply_failure_its_kind_and_last_attempt', () => {
  renderDetail(finding({ syncIssue: issue({ operation: 'reply', kind: 'NotFound', message: 'Not Found', attempts: 3 }) }))
  const alert = screen.getByTestId('review-finding-sync-failed')
  expect(alert).toHaveTextContent('The reply was not posted: Not Found')
  expect(screen.getByTestId('review-finding-sync-attempts')).toHaveTextContent(/NotFound · 3 attempts · last tried/)
  expect(alert).not.toHaveTextContent('Grant the reviewer account write access')
  expect(alert).not.toHaveTextContent('Refresh retries')
})

test('GH363_detail_alert_uses_reply_posted_copy_when_only_the_resolve_failed', () => {
  renderDetail(finding({ syncIssue: issue({ operation: 'resolve', kind: 'Rejected', message: permission }) }))
  const alert = screen.getByTestId('review-finding-sync-failed')
  expect(alert).toHaveTextContent(`Reply posted; the thread could not be resolved: ${permission}`)
  expect(alert).not.toHaveTextContent('The reply was not posted')
  expect(alert).not.toHaveTextContent('last reply failed to post')
  expect(alert).toHaveTextContent('Grant the reviewer account write access to this repository.')
})

test('GH363_retry_now_calls_the_finding_sync_retry_route', async () => {
  let retried: string | null = null
  let refreshed = false
  server.use(
    http.post('/api/review-findings/:id/sync/retry', ({ params }) => {
      retried = String(params.id)
      return HttpResponse.json({ reset: 1, handled: 1 })
    }),
    http.post('/api/review-runs/:id/refresh', () => {
      refreshed = true
      return new HttpResponse(null, { status: 204 })
    }),
  )
  const { queryClient } = renderDetail(finding({ syncIssue: issue({}) }))
  await userEvent.click(screen.getByTestId('review-finding-sync-retry'))
  await waitFor(() => expect(retried).toBe('id-F1'))
  await settleQueries(queryClient)
  expect(refreshed).toBe(false)
})

test('GH363_no_access_on_a_synced_finding_is_a_quiet_note_with_the_fix', () => {
  const message = 'Not resolved: the reviewer account bot has read access to acme/x, which can reply in a thread but not resolve it; grant it write access for threads to be resolved when fixed.'
  renderDetail(finding({ syncState: 'Synced', syncIssue: issue({ operation: 'resolve', kind: 'NoAccess', message }) }))
  expect(screen.queryByTestId('review-finding-sync-failed')).toBeNull()
  expect(screen.queryByTestId('review-finding-sync-retry')).toBeNull()
  const note = screen.getByTestId('review-finding-sync-note')
  expect(note).toHaveTextContent(message)
  expect(note).toHaveTextContent('Grant the reviewer account write access to this repository.')
})
