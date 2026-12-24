import type { Meta, StoryObj } from '@storybook/react'
import { serveReviewApi } from '../apiPageSeed'
import { QueueFilterBar } from './QueueFilterBar'
import { FILTERS } from './queueSeed'

const meta: Meta = { title: 'Review/Filter bar', beforeEach: serveReviewApi() }
export default meta

const noop = () => {}

/** The filter chips on their own: configured, one on, one of the viewer's own, and a search the server could not read. */
export const FilterBar: StoryObj = {
  render: () => (
    <QueueFilterBar chips={[...FILTERS.filters, ...FILTERS.saved].map((f) => ({ ...f,
      on: f.defaultOn || f.name === 'Has blockers' }))} onToggle={noop} onRemove={noop}
      search="size:HUGE author:@me" onSave={() => Promise.resolve()} saving={false} saveError={null}
      qualifiers={FILTERS.qualifiers} invalid="Unknown size HUGE: use XS, S, M, L or XL." />
  ),
}
