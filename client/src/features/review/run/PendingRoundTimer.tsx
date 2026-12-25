import { Button, Stack, Text, Tooltip } from '@mantine/core'
import { TbHourglass, TbHourglassOff } from 'react-icons/tb'
import type { ReviewRunSummaryDto } from '../../../api/reviewEngine'
import { notifyReviewError } from '../reviewErrors'
import { useNow } from '../useNow'
import { useRequestReviewRound } from '../useReview'
import { canReviewNow, fmtLeft, pendingRoundLines } from './pendingRound'
import { type GateRoundRights, gateRoundRefusal } from './runPause'

/**
 * GitHub #308: the debounced round a push is waiting for, as one control: a timer with the time left, the tooltip says why and when,
 * and a click reviews the latest changes now (`POST /rounds`, as "Review latest changes" does), which clears the
 * pending round so nothing fires at the old time. Shown only while a round is pending; it ticks from `dueAt` and moves when a push
 * resets it (the run-changed push refetches the run).
 */
export function PendingRoundTimer({ run, gate = null, size = 'xs' }: { run: ReviewRunSummaryDto; gate?: GateRoundRights | null; size?: 'xs' | 'compact-xs' }) {
  const pending = run.pendingRound
  const now = useNow(pending ? 10_000 : 60_000)
  const round = useRequestReviewRound(run.id)
  if (!pending || !run.subject.prNumber) return null
  // GitHub #310: at an open human gate the click decides it as Another round, so the gate's own rights apply.
  const refusal = gateRoundRefusal(gate)
  const canStart = canReviewNow(run) && !refusal
  const left = Date.parse(pending.dueAt) - now
  const label = (
    <Stack gap={2}>
      {pendingRoundLines(pending, now, canStart, refusal).map((line) => <Text size="xs" key={line}>{line}</Text>)}
    </Stack>
  )
  const button = (
    <Button
      size={size}
      variant="light"
      color={pending.paused ? 'yellow' : 'blue'}
      leftSection={pending.paused ? <TbHourglassOff size={14} /> : <TbHourglass size={14} />}
      loading={round.isPending}
      disabled={!canStart}
      aria-label={`Next review round ${left > 0 ? `in ${fmtLeft(left)}` : 'starting now'}${pending.paused ? ' (paused)' : ''}`}
      onClick={(event) => {
        event.stopPropagation()
        round.mutate({ expectedGateId: gate?.id }, { onError: (error) => notifyReviewError('Review latest changes failed', error) })
      }}
      data-testid="review-run-pending-round"
    >
      {pending.paused ? 'Paused' : fmtLeft(left)}
    </Button>
  )
  return (
    <Tooltip label={label} multiline w={320} withArrow openDelay={200}>
      {!canStart ? <span onClick={(event) => event.stopPropagation()}>{button}</span> : button}
    </Tooltip>
  )
}
