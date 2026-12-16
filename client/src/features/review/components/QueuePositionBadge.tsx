import { Badge, Tooltip } from '@mantine/core'
import type { ReviewRunSummaryDto } from '../../../api/reviewEngine'

/**
 * GitHub #293: a queued run's place in the review executor's queue ("#3 in queue"); the tooltip says what it waits for (the runs
 * ahead, and that live reviews go before eval and dry runs). Nothing for a run that is not queued.
 */
export function QueuePositionBadge({ run }: { run: ReviewRunSummaryDto }) {
  const queue = run.queue
  if (run.status !== 'Queued' || !queue) return null
  return (
    <Tooltip label={queue.waiting} multiline w={300} withinPortal>
      <Badge size="xs" variant="outline" color="gray" tt="none" data-testid="review-run-queue" data-position={queue.position}>
        #{queue.position} in queue
      </Badge>
    </Tooltip>
  )
}
