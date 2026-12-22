import type { Meta, StoryObj } from '@storybook/react'
import type { ContextMap, ContextMapEvidence, ContextMapItem, ContextMapKind } from '../../../api/reviewContextMap'
import { status, type StubCall } from '../../../stories/support/stubApi'
import { apiPage, daysAgo, serveReviewApi } from '../apiPageSeed'
import { runIdFor } from '../fake/seed'
import { ReviewContextMapPage } from './ReviewContextMapPage'

const seenOn = (...prs: number[]): ContextMapEvidence[] =>
  prs.map((n, i) => ({ runId: runIdFor(n), repo: 'lumen/payments-api', prNumber: n, at: daysAgo(1 + i * 6) }))

function item(kind: ContextMapKind, key: string, score: number, prs: number[], extra: Partial<ContextMapItem> = {}): ContextMapItem {
  return {
    kind, key, score, pullRequests: prs.length, runs: prs.length + 1, calls: prs.length * 3, outsidePackRuns: prs.length, heldRuns: 0,
    heldShare: 0,
    heldAndUsed: false, repoWide: prs.length >= 3, groups: ['correctness'], firstSeen: daysAgo(1 + prs.length * 6), lastSeen: daysAgo(1),
    pin: null,
    evidence: seenOn(...prs), ...extra,
  }
}

const ITEMS: ContextMapItem[] = [
  item('file', 'src/Refunds/RefundService.cs', 4.62, [612, 618, 609, 604, 596],
    { groups: ['correctness', 'data', 'security'], pin: 'pin' }),
  item('file', 'src/Api/Contracts/RefundRequest.cs', 3.18, [612, 604, 596, 588],
    { groups: ['api', 'correctness'], prefetched: 4, prefetchUsed: 3 }),
  item('folder', 'db/migrations', 2.94, [612, 618, 609], { groups: ['data'], heldRuns: 2, heldShare: 0.5, heldAndUsed: true }),
  item('pattern', 'IdempotencyKey', 1.87, [612, 604, 588], { groups: ['correctness', 'reliability'] }),
  item('file', 'docs/adr/0014-minor-unit-amounts.md', 0.93, [612, 596], { groups: ['data'] }),
  item('file', 'src/Payments.Client/Generated/RefundsClient.g.cs', 0.71, [604],
    { groups: ['api'], pin: 'exclude', prefetched: 3, prefetchUsed: 0 }),
  item('pattern', 'TimeProvider|DateTime\\.UtcNow', 0.44, [618], { groups: ['reliability'] }),
]

const MAP: ContextMap = {
  repo: 'lumen/payments-api', repos: ['lumen/payments-api'], halfLifeDays: 30, minPullRequests: 3, since: daysAgo(90), truncated: false,
  items: ITEMS,
}

const page = (query = '?repo=lumen%2Fpayments-api') =>
  apiPage(`/reviews/context-map${query}`, '/reviews/context-map', <ReviewContextMapPage />)

/** What reviewers of one repository had to look up beyond the files they were given (`/reviews/context-map?repo=`). */
const meta: Meta = {
  title: 'Review/Context map',
  parameters: { layout: 'fullscreen' },
  beforeEach: serveReviewApi({
    'GET /api/review-context/map': ({ url }: StubCall) => {
      const kind = url.searchParams.get('kind')
      return { ...MAP, items: ITEMS.filter((i) => !kind || i.kind === kind) }
    },
  }),
}
export default meta

type Story = StoryObj

/** payments-api: files, folders and searches, one pinned, one excluded, two with prefetch results. */
export const Items: Story = { render: () => page() }

/** Opened from the menu, with no repository chosen. */
export const NoRepository: Story = { render: () => page('') }

/** A repository whose reviewers needed nothing beyond their files. */
export const Empty: Story = {
  beforeEach: serveReviewApi({ 'GET /api/review-context/map': { ...MAP, items: [] } }),
  render: () => page(),
}

/** The viewer may not read the repository. */
export const LoadError: Story = {
  beforeEach: serveReviewApi({ 'GET /api/review-context/map': status(404, { title: 'No runs you can see in lumen/payments-api.' }) }),
  render: () => page(),
}

/** The same items on a phone. */
export const OnPhone: Story = { globals: { viewport: { value: 'iphone12' } }, render: () => page() }
