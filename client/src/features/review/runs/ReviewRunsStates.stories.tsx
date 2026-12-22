import { Stack } from '@mantine/core'
import type { Meta, StoryObj } from '@storybook/react'
import type { ReactElement } from 'react'
import { userEvent, within } from 'storybook/test'
import type { DryRunBulkPublishDto, DryRunPublishItemDto, ReviewRunSummaryDto } from '../../../api/reviewEngine'
import { status } from '../../../stories/support/stubApi'
import { apiPage, daysAgo, serveReviewApi, STORY_NOW } from '../apiPageSeed'
import { runIdFor } from '../fake/seed'
import { BUSY_RUNS, CUSTOM_SECTIONS, EVERY_SECTION, KPIS, POLLING, POLLING_FAILED, runsRoutes } from '../queue/queueSeed'
import { ReviewRunsPage } from '../ReviewRunsPage'
import { EMPTY_RUNS_FILTERS, useReviewUiStore } from '../useReviewUiStore'
import { PollingStrip } from './PollingStrip'
import { PublishDryRunsModal } from './PublishDryRunsModal'
import { ReviewExtensionsModal } from './ReviewExtensionsModal'
import { RunsKpiStrip } from './RunsKpiStrip'

const NOW = Date.parse(STORY_NOW)
const REPOS = ['lumen/payments-api', 'lumen/web-portal']

const serve = (runs: ReviewRunSummaryDto[], extra: Parameters<typeof serveReviewApi>[0] = {}) => () => {
  useReviewUiStore.setState({ runsFilters: EMPTY_RUNS_FILTERS, runsView: 'table' })
  return serveReviewApi({ ...runsRoutes(runs), ...extra })()
}
const list = (query: string) => apiPage(`/reviews${query}`, '/reviews', <ReviewRunsPage />)
const part = (element: ReactElement) => apiPage('/', '/', element)

const dryRun = (n: number, title: string, result: DryRunPublishItemDto['result'],
  extra: Partial<DryRunPublishItemDto> = {}): DryRunPublishItemDto => ({
  runId: runIdFor(n), url: `https://github.com/lumen/payments-api/pull/${n}`, repo: 'lumen/payments-api', prNumber: n, title,
  headSha: 'a91be60f21d3c8', startedAt: daysAgo(1), outcome: 'findings',
  openFindings: 2, writes: ['review with 2 inline comments', 'status antiphon/review: failure'], result, detail: null, ...extra,
})

const PREVIEW: DryRunBulkPublishDto = {
  preview: true, approve: false, wouldPublish: 2, published: 0, skippedStale: 1, skippedClosed: 1, skippedOther: 0, failed: 0,
  truncated: false,
  items: [
    dryRun(612, 'Refunds: idempotency keys and partial refunds', 'would-publish'),
    dryRun(604, 'Webhooks: retry delivery with jittered backoff', 'would-publish',
      { outcome: 'clean', openFindings: 0, writes: ['status antiphon/review: success'] }),
    dryRun(618, 'Ledger: reconcile partial refunds nightly', 'skipped-stale', { detail: 'PR moved since this dry run (now at e41b07c)' }),
    dryRun(602, 'Idempotency store: index by merchant', 'skipped-closed', { detail: 'PR is merged' }),
  ],
}

const EXTENSIONS = [
  {
    name: 'ticket-context', kind: 'http', enabled: true, testEnabled: true,
    inputSchema: { type: 'object', properties: { ticket: { type: 'string' } }, required: ['ticket'] },
    outputSchema: { type: 'object', properties: { summary: { type: 'string' } } },
  },
  { name: 'licence-scan', kind: 'command', enabled: false, testEnabled: false, inputSchema: null, outputSchema: null },
]

/** The runs list (`/reviews`) by section, its error and empty states, and the parts around it. */
const meta: Meta = {
  title: 'Review/Review runs states',
  parameters: { layout: 'fullscreen' },
}
export default meta

type Story = StoryObj

/** Every section, all opened: mine, mine waiting on others (with who), my team, other teams, unauthored or unowned, and the rest. */
export const EverySection: Story = { beforeEach: serve(EVERY_SECTION), render: () => list('?group=sections&collapsed=none&finished=show') }

/** The sections as they open by default, with the ones about other people closed. */
export const SectionsByDefault: Story = { beforeEach: serve(EVERY_SECTION), render: () => list('?group=sections') }

/** 72 runs, 57 of them at a gate, in sections. */
export const SectionsVeryBusy: Story = { beforeEach: serve([...EVERY_SECTION, ...BUSY_RUNS]), render: () => list('?group=sections') }

const REFUND_RUNS = EVERY_SECTION.map((r) => (
  /refund/i.test(r.subject.title) ? { ...r, sections: [...(r.sections ?? []), 'my:refunds'] } : r))

const TWO_SECTIONS = {
  ...CUSTOM_SECTIONS, sections: CUSTOM_SECTIONS.sections.map((s) => (s.key === 'my:refunds' ? { ...s, name: 'Refund work' } : s)),
}

/** Two custom sections: Hotfixes, set up for the team, and Refunds, which Alice made. */
export const CustomSections: Story = {
  beforeEach: serve(REFUND_RUNS, runsRoutes(REFUND_RUNS, TWO_SECTIONS)),
  render: () => list('?group=sections'),
}

/** A link with the Refund work section chosen; it filters only where sections are saved filters. */
export const OneSavedFilter: Story = { ...CustomSections, render: () => list('?group=sections&saved=my:refunds') }

/** 72 runs on a phone. */
export const VeryBusyOnPhone: Story = { ...SectionsVeryBusy, globals: { viewport: { value: 'iphone12' } } }

/** The sections on a phone. */
export const SectionsOnPhone: Story = { ...SectionsByDefault, globals: { viewport: { value: 'iphone12' } } }

/** The list could not be read. */
export const LoadError: Story = {
  beforeEach: serve([], { 'GET /api/review-runs': status(500, { title: 'The review database did not answer.' }) }),
  render: () => list('?group=sections'),
}

/** The four numbers above the list and the models used; each is a filter. */
export const KpiStrip: Story = {
  beforeEach: serve(EVERY_SECTION),
  render: () => part(<RunsKpiStrip kpis={KPIS} runs={EVERY_SECTION} />),
}

/** The code host polling line after a clean pass. */
export const Polling: Story = { beforeEach: serve([], { 'GET /api/review-polling': POLLING }),
  render: () => part(<PollingStrip now={NOW} />) }

/** The same after a pass one repository failed: GitHub's rate limit. */
export const PollingFailed: Story = {
  beforeEach: serve([], { 'GET /api/review-polling': POLLING_FAILED }),
  render: () => part(<PollingStrip now={NOW} />),
}

/** Publishing dry runs in bulk, previewed: two would post, one pull request moved and one is merged. */
export const PublishDryRuns: Story = {
  beforeEach: serve([], { 'POST /api/review-runs/publish-dry-runs': PREVIEW }),
  render: () => part(<PublishDryRunsModal opened onClose={() => {}} repos={REPOS} repo="lumen/payments-api" />),
  play: async ({ canvasElement }) => {
    const body = within(canvasElement.ownerDocument.body)
    await userEvent.click(await body.findByTestId('publish-dry-runs-preview'))
    await body.findByTestId('publish-dry-runs-report')
  },
}

/** The registered review extensions, one chosen to test. */
export const Extensions: Story = {
  beforeEach: serve([], { 'GET /api/review-extensions': EXTENSIONS }),
  render: () => part(<Stack mih={700}><ReviewExtensionsModal onClose={() => {}} /></Stack>),
  play: async ({ canvasElement }) => {
    const body = within(canvasElement.ownerDocument.body)
    await userEvent.click(await body.findByRole('textbox', { name: 'Extension' }))
    await userEvent.click(await body.findByRole('option', { name: /ticket-context/ }))
  },
}
