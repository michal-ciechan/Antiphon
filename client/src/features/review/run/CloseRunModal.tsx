import { Alert, Button, Group, Modal, Stack, Text, Textarea } from '@mantine/core'
import { notifications } from '@mantine/notifications'
import { useState } from 'react'
import { ReviewProblemText } from '../components/ReviewProblem'
import { reviewProblem, type ReviewProblem } from '../reviewErrors'
import { useCloseReviewRun } from '../useReview'

/** The server's limit on a close reason. */
export const MAX_CLOSE_REASON = 2000

/** A refusal as the modal shows it: a merged run (409) and a missing run (404) get a plain sentence. */
function closeProblem(error: unknown): ReviewProblem {
  const problem = reviewProblem(error, 'The review API refused to close the run.')
  if (problem.status === 409 && problem.code === 'review_run_finished') return { ...problem, detail: 'This run is already merged.' }
  if (problem.status === 404) return { ...problem, detail: 'This run no longer exists or is not yours to see.' }
  return problem
}

function CloseForm({ runId, onDone }: { runId: string; onDone: () => void }) {
  const close = useCloseReviewRun(runId)
  const [reason, setReason] = useState('')
  const problem = close.error ? closeProblem(close.error) : null

  return (
    <form
      data-testid="review-close-form"
      onSubmit={(e) => {
        e.preventDefault()
        const text = reason.trim()
        close.mutate(text ? { reason: text } : {}, {
          onSuccess: () => {
            notifications.show({ color: 'gray', message: 'Run closed.' })
            onDone()
          },
        })
      }}
    >
      <Stack gap="sm">
        <Textarea
          size="xs"
          label="Reason"
          description={`Optional. Kept in the run's history. ${reason.length}/${MAX_CLOSE_REASON}`}
          placeholder="Superseded by a newer pull request."
          autosize
          minRows={3}
          maxRows={8}
          maxLength={MAX_CLOSE_REASON}
          data-autofocus
          data-testid="review-close-reason"
          value={reason}
          onChange={(e) => setReason(e.currentTarget.value)}
        />
        {problem && (
          <Alert color="danger" variant="light" p={8} title={<Text size="xs" fw={700}>Not closed</Text>} data-testid="review-close-error">
            <ReviewProblemText problem={problem} />
          </Alert>
        )}
        <Text size="xs" c="dimmed">
          Closing ends the run's outstanding reviews and gates. Its findings and history stay.
        </Text>
        <Group justify="flex-end" gap="xs">
          <Button size="xs" variant="subtle" color="gray" onClick={onDone}>
            Cancel
          </Button>
          <Button size="xs" color="danger" type="submit" loading={close.isPending} data-testid="review-close-submit">
            Close run
          </Button>
        </Group>
      </Stack>
    </form>
  )
}

/** `POST /api/review-runs/{id}/close`: confirm, with an optional reason; a refusal (409, 404) shows in the modal. */
export function CloseRunModal({ runId, opened, onClose }: { runId: string; opened: boolean; onClose: () => void }) {
  return (
    <Modal opened={opened} onClose={onClose} title={<Text fw={700}>Close this review run?</Text>} size="md">
      {/* mounted only while open, so each opening starts from a clean form and no stale refusal */}
      {opened && <CloseForm runId={runId} onDone={onClose} />}
    </Modal>
  )
}
