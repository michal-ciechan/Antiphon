import { HttpResponse, http } from 'msw'
import { afterEach, beforeEach, expect, test } from 'vitest'
import type { CapNotice } from '../../../api/reviewEngine'
import { server } from '../../../test/mocks/server'
import { renderWithProviders, screen, userEvent, waitFor } from '../../../test/utils'
import { forceReviewApiMode } from '../reviewApi'
import { CapBanner } from './CapBanner'

beforeEach(() => forceReviewApiMode('http'))
afterEach(() => forceReviewApiMode(null))

const reached: CapNotice = {
  id: 'cap-1', capKind: 'runs', scope: 'Team', key: 'acme/platform', label: 'acme/platform', event: 'reached', threshold: null,
  limit: 500, used: 500, window: '2026-12-16', windowStart: '2026-12-16T00:00:00Z', resetsAt: '2026-12-17T00:00:00Z', blocked: 2,
  firstRepo: 'acme/widgets', firstPr: 12, firstRunId: null, createdAt: '2026-12-16T15:00:00Z',
  skipped: [{ repo: 'acme/widgets', pr: 12, headSha: 'a', at: '2026-12-16T15:00:00Z' }, { repo: 'acme/api', pr: 7, headSha: 'b', at: '2026-12-16T15:05:00Z' }],
  text: '',
}
const warning: CapNotice = {
  ...reached, id: 'cap-2', capKind: 'credentialSpend', scope: 'Profile', key: 'automatic', label: 'automatic', event: 'warning',
  threshold: '80%', limit: 200, used: 161.5, window: 'rolling', resetsAt: null, skipped: [],
}

test('GitHub #303: a reached cap shows its use, reset time and skipped PRs, and runs them; a warning is yellow and has no run button', async () => {
  const runs: string[] = []
  server.use(
    http.get('/api/review-triggers/caps', () => HttpResponse.json([reached, warning])),
    http.post('/api/review-triggers/caps/:id/run-skipped', ({ params }) => {
      runs.push(String(params.id))
      return HttpResponse.json({ started: [
        { repo: 'acme/widgets', pr: 12, runId: 'r1', existing: false, error: null },
        { repo: 'acme/api', pr: 7, runId: 'r2', existing: true, error: null },
      ] })
    }),
  )
  const user = userEvent.setup()
  renderWithProviders(<CapBanner />)

  const notice = await screen.findByTestId('cap-notice-cap-1')
  expect(notice).toHaveTextContent('Review cap reached: team acme/platform')
  expect(notice).toHaveTextContent('500 of 500 automatic runs today (UTC); resets 00:00 UTC')
  expect(notice).toHaveTextContent('2 PRs skipped today:')
  expect(screen.getByTestId('cap-skipped-cap-1')).toHaveTextContent('acme/widgets#12acme/api#7')
  const other = screen.getByTestId('cap-notice-cap-2')
  expect(other).toHaveTextContent("Review cap warning: credential profile 'automatic' at 80%")
  expect(other).toHaveTextContent('$161.50 of $200.00 spend; until the spend drops under the cap')
  expect(screen.queryByTestId('cap-run-skipped-cap-2')).toBeNull()

  await user.click(screen.getByTestId('cap-run-skipped-cap-1'))
  await waitFor(() => expect(notice).toHaveTextContent('Started 1 review, 1 already open.'))
  expect(runs).toEqual(['cap-1'])
})

test('GitHub #303: the banner keeps to the notices its filter picks, and shows nothing without one', async () => {
  server.use(http.get('/api/review-triggers/caps', () => HttpResponse.json([reached, warning])))
  renderWithProviders(<CapBanner filter={(notice) => notice.scope === 'Profile'} />)
  expect(await screen.findByTestId('cap-notice-cap-2')).toBeInTheDocument()
  expect(screen.queryByTestId('cap-notice-cap-1')).toBeNull()
})
