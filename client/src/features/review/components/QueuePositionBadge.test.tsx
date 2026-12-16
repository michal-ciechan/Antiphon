import { describe, expect, it } from 'vitest'
import type { ReviewRunSummaryDto } from '../../../api/reviewEngine'
import { renderWithProviders, screen, userEvent } from '../../../test/utils'
import { createFakeReviewApi } from '../fake/fakeReviewApi'
import { QueuePositionBadge } from './QueuePositionBadge'
import { byQueuePosition } from './queuePosition'

// GitHub #293: a queued run's place in the executor's queue, with what it waits for in the tooltip.
const fake = createFakeReviewApi({ latencyMs: 0, now: () => Date.parse('2026-12-16T12:00:00Z') })

async function aRun(overrides: Partial<ReviewRunSummaryDto>): Promise<ReviewRunSummaryDto> {
  const base = (await fake.listRuns({})).items[0]
  return { ...base, status: 'Queued', queue: null, ...overrides }
}

describe('QueuePositionBadge (GitHub #293)', () => {
  it('shows the position of a queued run and says what it waits for', async () => {
    const waiting = '4 queued runs ahead, 3 of them live: live reviews go before eval and dry runs'
    renderWithProviders(<QueuePositionBadge run={await aRun({ queue: { position: 5, ahead: 4, liveAhead: 3, waiting } })} />)

    const badge = screen.getByTestId('review-run-queue')
    expect(badge).toHaveTextContent('#5 in queue')
    expect(badge).toHaveAttribute('data-position', '5')
    await userEvent.hover(badge)
    expect(await screen.findByText(waiting)).toBeInTheDocument()
  })

  it('shows nothing for a run that is not queued, or a queued run with no known place', async () => {
    const queue = { position: 1, ahead: 0, liveAhead: 0, waiting: 'next' }
    const { unmount } = renderWithProviders(<QueuePositionBadge run={await aRun({ status: 'Running', queue })} />)
    expect(screen.queryByTestId('review-run-queue')).toBeNull()
    unmount()
    renderWithProviders(<QueuePositionBadge run={await aRun({ queue: null })} />)
    expect(screen.queryByTestId('review-run-queue')).toBeNull()
  })

  it('orders queued runs by their place, unknown places last', async () => {
    const place = (position: number) => ({ position, ahead: position - 1, liveAhead: 0, waiting: '' })
    const runs = [await aRun({ id: 'c', queue: null }), await aRun({ id: 'b', queue: place(2) }), await aRun({ id: 'a', queue: place(1) })]

    expect(byQueuePosition(runs).map((r) => r.id)).toEqual(['a', 'b', 'c'])
    expect(runs.map((r) => r.id)).toEqual(['c', 'b', 'a'])
  })
})
