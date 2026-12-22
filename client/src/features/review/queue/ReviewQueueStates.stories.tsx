import type { Meta, StoryObj } from '@storybook/react'
import type { QueueScope } from '../../../api/reviewEngine'
import { status, type StubRoutes } from '../../../stories/support/stubApi'
import { apiPage, serveReviewApi } from '../apiPageSeed'
import { ReviewQueuePage } from '../ReviewQueuePage'
import { useReviewUiStore } from '../useReviewUiStore'
import { QueueFilterBar } from './QueueFilterBar'
import { BUSY_QUEUE, CUSTOM_SECTIONS, FILTERS, QUEUE, queueRoutes } from './queueSeed'

const page = () => apiPage('/review-queue', '/review-queue', <ReviewQueuePage />)

/** The queue open on one tab, with `routes` answering it. */
const serve = (scope: QueueScope, routes: StubRoutes) => () => {
  useReviewUiStore.setState({ queueScope: scope })
  const stop = serveReviewApi(routes)()
  return () => {
    stop()
    useReviewUiStore.setState({ queueScope: 'Mine' })
  }
}

const NOTHING = { Mine: [], MyPrs: [], Teams: [], All: [] }

/** The review queue (`/review-queue`) as Alice Smith, in the states Review/Review queue does not show. */
const meta: Meta = {
  title: 'Review/Review queue states',
  parameters: { layout: 'fullscreen' },
}
export default meta

type Story = StoryObj

/** Alice's own pull requests waiting for approval: on Hugo Martin, on Dana Ruiz, and on a team nobody has claimed for. */
export const MyPrsWaitingOnOthers: Story = { beforeEach: serve('MyPrs', queueRoutes(QUEUE)), render: page }

/** What waits on Alice's team: a gate past its SLA that somebody passed on, a dispute, and one Kenji Sato took. */
export const MyTeam: Story = { beforeEach: serve('Teams', queueRoutes(QUEUE)), render: page }

/** A section the team configured (Hotfixes) and one of Alice's own (Refunds) above the rest. */
export const CustomSections: Story = {
  beforeEach: serve('All', {
    ...queueRoutes({ ...QUEUE, All: QUEUE.All.map((i) => (/refund/i.test(i.run.subject.title) ? { ...i,
      run: { ...i.run, sections: ['my:refunds'] } } : i)) }, CUSTOM_SECTIONS),
  }),
  render: page,
}

/** Everything, on a bad day: 57 gates over five repositories, some days past their SLA. */
export const VeryBusy: Story = { beforeEach: serve('All', queueRoutes(BUSY_QUEUE)), render: page }

/** Nothing waits on anyone. */
export const Empty: Story = { beforeEach: serve('Mine', queueRoutes(NOTHING)), render: page }

/** The queue could not be read. */
export const LoadError: Story = {
  beforeEach: serve('Mine', { ...queueRoutes(NOTHING), 'GET /api/review-queue': status(503, { title: 'The review engine is starting.' }) }),
  render: page,
}

/** The team's queue on a phone. */
export const OnPhone: Story = { ...MyTeam, globals: { viewport: { value: 'iphone12' } } }

const noop = () => {}

/** The filter chips on their own: configured, one on, one of the viewer's own, and a search the server could not read. */
export const FilterBar: Story = {
  beforeEach: serveReviewApi(),
  parameters: { layout: 'padded' },
  render: () => (
    <QueueFilterBar chips={[...FILTERS.filters, ...FILTERS.saved].map((f) => ({ ...f,
      on: f.defaultOn || f.name === 'Has blockers' }))} onToggle={noop} onRemove={noop}
      search="size:HUGE author:@me" onSave={() => Promise.resolve()} saving={false} saveError={null}
      qualifiers={FILTERS.qualifiers} invalid="Unknown size HUGE: use XS, S, M, L or XL." />
  ),
}
