import { Alert, Button, Group, Modal, Stack, Text, Textarea, Tooltip } from '@mantine/core'
import { notifications } from '@mantine/notifications'
import { useState } from 'react'
import { TbChecklist } from 'react-icons/tb'
import type { ReviewRunSummaryDto } from '../../../api/reviewEngine'
import { ReviewProblemText } from '../components/ReviewProblem'
import { reviewProblem } from '../reviewErrors'
import { useCheckFixes } from '../useReview'
import { canCheckFixes, fixCheckResultText } from './fixCheck'

/** The server's limit on a steer prompt. */
const MAX_STEER = 4000

function CheckFixesForm({ runId, onDone }: { runId: string; onDone: () => void }) {
  const check = useCheckFixes(runId)
  const [steer, setSteer] = useState('')
  const problem = check.error ? reviewProblem(check.error, 'The review API refused the fix check.') : null
  return (
    <form
      data-testid="review-fix-check-form"
      onSubmit={(e) => {
        e.preventDefault()
        const steerPrompt = steer.trim()
        check.mutate(steerPrompt ? { steerPrompt } : {}, {
          onSuccess: (report) => {
            notifications.show({ color: 'gray', title: 'Fix check done', message: fixCheckResultText(report) })
            onDone()
          },
        })
      }}
    >
      <Stack gap="sm">
        <Textarea
          size="xs"
          label="Steer prompt"
          description="Optional. The fix check reads it as a human steer."
          placeholder="Focus on F29."
          autosize
          minRows={2}
          maxRows={6}
          maxLength={MAX_STEER}
          data-autofocus
          data-testid="review-fix-check-steer"
          value={steer}
          onChange={(e) => setSteer(e.currentTarget.value)}
        />
        {problem && (
          <Alert color="danger" variant="light" p={8} title={<Text size="xs" fw={700}>Not checked</Text>} data-testid="review-fix-check-error">
            <ReviewProblemText problem={problem} />
          </Alert>
        )}
        <Text size="xs" c="dimmed">
          Antiphon checks the open findings, a person&apos;s Fixed and agreed findings whose author named a fixing commit against the PR&apos;s
          current head. It replies on their threads and resolves confirmed fixes. No review round runs and no reviewer is called.
        </Text>
        <Group justify="flex-end" gap="xs">
          <Button size="xs" variant="subtle" color="gray" onClick={onDone}>
            Cancel
          </Button>
          <Button size="xs" type="submit" loading={check.isPending} data-testid="review-fix-check-submit">
            Check fixes
          </Button>
        </Group>
      </Stack>
    </form>
  )
}

/** `POST /api/review-runs/{id}/fix-check`: only the fix check, with an optional steer; a refusal (409) shows in the modal. */
export function CheckFixesModal({ runId, opened, onClose }: { runId: string; opened: boolean; onClose: () => void }) {
  return (
    <Modal opened={opened} onClose={onClose} title={<Text fw={700}>Check fixes</Text>} size="md">
      {/* mounted only while open, so each opening starts from a clean form and no stale refusal */}
      {opened && <CheckFixesForm runId={runId} onDone={onClose} />}
    </Modal>
  )
}

/** GitHub #320: the Check fixes button and its modal, on the run page and in each queue row. */
export function CheckFixesButton({ run, size = 'xs' }: { run: ReviewRunSummaryDto; size?: 'xs' | 'compact-xs' }) {
  const [open, setOpen] = useState(false)
  if (!canCheckFixes(run)) return null
  return (
    <>
      <Tooltip label="Checks which findings the latest commits fixed, without a review round" withArrow openDelay={300}>
        <Button size={size} variant="default" leftSection={<TbChecklist size={size === 'xs' ? 14 : 12} />} onClick={() => setOpen(true)}
          data-testid="review-run-check-fixes">
          Check fixes
        </Button>
      </Tooltip>
      <CheckFixesModal runId={run.id} opened={open} onClose={() => setOpen(false)} />
    </>
  )
}
