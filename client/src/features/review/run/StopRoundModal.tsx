import { Alert, Button, Group, Modal, Stack, Text, Textarea } from '@mantine/core'
import { notifications } from '@mantine/notifications'
import { useState } from 'react'
import type { ReviewRunDetailDto } from '../../../api/reviewEngine'
import { ReviewProblemText } from '../components/ReviewProblem'
import { reviewProblem } from '../reviewErrors'
import { useStopReviewRound } from '../useReview'
import { MAX_CLOSE_REASON } from './CloseRunModal'

interface StopProps { run: ReviewRunDetailDto; onClose: () => void; onCloseRun: () => void }

function StopForm({ run, onClose, onCloseRun }: StopProps) {
  const stop = useStopReviewRound(run.id)
  const [reason, setReason] = useState('')
  const problem = stop.error ? reviewProblem(stop.error, 'The review API refused to stop the round.') : null
  return (
    <form onSubmit={(e) => {
      e.preventDefault()
      stop.mutate(reason.trim() ? { reason: reason.trim() } : {}, {
        onSuccess: () => {
          notifications.show({ color: 'gray', message: `Round ${run.round} stopped. The review stays open.` })
          onClose()
        },
      })
    }}>
      <Stack gap="sm">
        <Text size="sm">
          The reviewers stop and nothing from this round is posted. The review stays open: the next push, or asking for another round, reviews
          the same changes.
        </Text>
        <Textarea size="xs" label="Reason" description="Optional. Shown on the review." autosize minRows={2} maxRows={6} maxLength={MAX_CLOSE_REASON}
          data-autofocus data-testid="review-stop-reason" value={reason} onChange={(e) => setReason(e.currentTarget.value)} />
        {problem && (
          <Alert color="danger" variant="light" p={8} title={<Text size="xs" fw={700}>Not stopped</Text>}>
            <ReviewProblemText problem={problem} />
          </Alert>
        )}
        <Group justify="space-between" gap="xs">
          <Button size="xs" variant="subtle" color="danger" onClick={onCloseRun}>Close the whole review</Button>
          <Group gap="xs">
            <Button size="xs" variant="subtle" color="gray" onClick={onClose}>Cancel</Button>
            <Button size="xs" type="submit" loading={stop.isPending} data-testid="review-stop-submit">Stop round {run.round}</Button>
          </Group>
        </Group>
      </Stack>
    </form>
  )
}

/** GitHub #373: stops the round being reviewed and keeps the review open. */
export function StopRoundModal({ opened, ...props }: StopProps & { opened: boolean }) {
  return (
    <Modal opened={opened} onClose={props.onClose} title={<Text fw={700}>Stop round {props.run.round}?</Text>} size="md">
      {opened && <StopForm {...props} />}
    </Modal>
  )
}
