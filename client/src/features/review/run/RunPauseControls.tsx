import { Alert, Button, Group, Modal, Select, Stack, Text, Textarea, Tooltip } from '@mantine/core'
import { notifications } from '@mantine/notifications'
import { useState } from 'react'
import { TbPlayerPause, TbPlayerPlay, TbRefreshDot } from 'react-icons/tb'
import type { ReviewGateDto, ReviewRunSummaryDto } from '../../../api/reviewEngine'
import { ReviewProblemText } from '../components/ReviewProblem'
import { reviewProblem, notifyReviewError } from '../reviewErrors'
import { fmtAgo, shortSha } from '../reviewFormat'
import { FINISHED_STATUSES } from '../runs/runFilters'
import { canPause, fmtUntil, gateRoundRefusal, MAX_PAUSE_REASON, newCommitsText, pausedText, untilChoices } from './runPause'
import { usePauseReviewRun, useRequestReviewRound, useResumeReviewRun } from '../useReview'

function PauseForm({ runId, onDone }: { runId: string; onDone: () => void }) {
  const pause = usePauseReviewRun(runId)
  const [reason, setReason] = useState('')
  // GitHub #297: an optional auto-resume time, from presets worked out when the form opens.
  const [choices] = useState(() => untilChoices(Date.now()))
  const [resume, setResume] = useState('never')
  const until = choices.find((c) => c.value === resume)?.until ?? null
  const problem = pause.error ? reviewProblem(pause.error, 'The review API refused to pause the run.') : null
  return (
    <form
      onSubmit={(e) => {
        e.preventDefault()
        pause.mutate({ reason: reason.trim() || null, until }, {
          onSuccess: () => {
            notifications.show({
              color: 'gray',
              message: until
                ? `Automatic review rounds paused until ${fmtUntil(until)}. New commits start no round until then.`
                : 'Automatic review rounds paused. New commits start no round until you resume.',
            })
            onDone()
          },
        })
      }}
    >
      <Stack gap="sm">
        <Textarea
          size="xs"
          label="Reason"
          description={`Optional. Shown on the run, in the queue and on the pull request. ${reason.length}/${MAX_PAUSE_REASON}`}
          placeholder="Pairing on it; big refactor in progress, review at the end."
          autosize
          minRows={2}
          maxRows={6}
          maxLength={MAX_PAUSE_REASON}
          data-autofocus
          data-testid="review-pause-reason"
          value={reason}
          onChange={(e) => setReason(e.currentTarget.value)}
        />
        <Select
          size="xs"
          label="Resume automatically"
          description="Optional. Automatic rounds come back by themselves at this time."
          data={choices.map((c) => ({ value: c.value, label: c.until ? `${c.label} (${fmtUntil(c.until)})` : c.label }))}
          value={resume}
          onChange={(value) => setResume(value ?? 'never')}
          allowDeselect={false}
          data-testid="review-pause-until"
        />
        {problem && (
          <Alert color="danger" variant="light" p={8} title={<Text size="xs" fw={700}>Not paused</Text>} data-testid="review-pause-error">
            <ReviewProblemText problem={problem} />
          </Alert>
        )}
        <Text size="xs" c="dimmed">
          Pushes stop starting review rounds on this pull request. "Review latest changes" still reviews the current head, and the pause
          stays until someone resumes it (here or with <code>/antiphon resume</code>) or its auto-resume time comes.
        </Text>
        <Group justify="flex-end" gap="xs">
          <Button size="xs" variant="subtle" color="gray" onClick={onDone}>
            Cancel
          </Button>
          <Button size="xs" type="submit" loading={pause.isPending} leftSection={<TbPlayerPause size={14} />} data-testid="review-pause-submit">
            Pause automatic rounds
          </Button>
        </Group>
      </Stack>
    </form>
  )
}

/** CARD-2540: "Pause auto re-review", which asks for an optional reason. */
export function PauseButton({ run }: { run: ReviewRunSummaryDto }) {
  const [open, setOpen] = useState(false)
  if (!canPause(run) || run.paused) return null
  return (
    <>
      <Modal opened={open} onClose={() => setOpen(false)} title={<Text fw={700}>Pause automatic re-review?</Text>} size="md">
        {open && <PauseForm runId={run.id} onDone={() => setOpen(false)} />}
      </Modal>
      <Tooltip label="New commits stop starting review rounds on this pull request until it is resumed" withArrow openDelay={300}>
        <Button size="xs" variant="default" leftSection={<TbPlayerPause size={14} />} onClick={() => setOpen(true)} data-testid="review-run-pause">
          Pause auto re-review
        </Button>
      </Tooltip>
    </>
  )
}

/**
 * CARD-2540: "Review latest changes", shown when the head moved past the last review, whatever the pause: a round on the current head
 * (`POST /rounds`, no steer; "Request review round" is the custom one). A paused pull request stays paused. GitHub #310: at an open human
 * gate (`gate`) the server decides that gate as Another round, as the viewer, so the button is disabled, with the reason, for a viewer who
 * cannot decide it.
 */
export function ReviewLatestButton({ run, gate = null, size = 'xs' }: { run: ReviewRunSummaryDto; gate?: ReviewGateDto | null; size?: 'xs' | 'compact-xs' }) {
  const round = useRequestReviewRound(run.id)
  if (!run.behindHeadSha || FINISHED_STATUSES.includes(run.status)) return null
  const refusal = gateRoundRefusal(gate)
  const what = gate
    ? `Decides the open gate as Another round, as you: a review round on the current head (${shortSha(run.behindHeadSha)})`
    : `Starts a review round on the current head (${shortSha(run.behindHeadSha)})`
  return (
    <Tooltip label={`${newCommitsText(run)}. ${refusal ?? what}${!refusal && run.paused ? '; automatic rounds stay paused' : ''}`} withArrow multiline w={320}
      openDelay={300}>
      <Button
        size={size}
        leftSection={<TbRefreshDot size={size === 'xs' ? 14 : 12} />}
        loading={round.isPending}
        disabled={!!refusal}
        onClick={(event) => {
          event.stopPropagation()
          round.mutate({}, { onError: (error) => notifyReviewError('Review latest changes failed', error) })
        }}
        data-testid="review-run-review-latest"
      >
        Review latest changes
      </Button>
    </Tooltip>
  )
}

/** CARD-2540: the paused banner: who paused automatic rounds, why and since when, the new commits waiting, and Resume. */
export function PausedBanner({ run, now }: { run: ReviewRunSummaryDto; now: number }) {
  const resume = useResumeReviewRun(run.id)
  const paused = run.paused
  if (!paused) return null
  return (
    <Alert color="yellow" variant="light" p={8} icon={<TbPlayerPause size={16} />} data-testid="review-run-paused"
      title={<Text size="xs" fw={700}>⏸ {pausedText(paused)} · since {fmtAgo(paused.at, now)}</Text>}>
      <Group justify="space-between" gap="xs" wrap="wrap">
        <Text size="xs">
          {paused.until ? `New commits start no round until it resumes, by itself at ${fmtUntil(paused.until)} or sooner.` : 'New commits start no round until it is resumed.'}
          {run.behindHeadSha && ` ${newCommitsText(run)} (${shortSha(run.behindHeadSha)}): "Review latest changes" reviews them.`}
        </Text>
        {canPause(run) && (
          <Button size="compact-xs" variant="light" color="yellow" leftSection={<TbPlayerPlay size={12} />} loading={resume.isPending}
            onClick={() => resume.mutate(undefined, {
              onSuccess: () => notifications.show({ color: 'gray', message: 'Automatic review rounds resumed.' }),
            })}
            data-testid="review-run-resume">
            Resume
          </Button>
        )}
      </Group>
    </Alert>
  )
}

/**
 * GitHub #297: Pause and Resume on a queue row: Resume when the run's PR is paused, else Pause with the same form as the run page (a
 * reason and an auto-resume time).
 */
export function QueuePauseAction({ run }: { run: ReviewRunSummaryDto }) {
  const [open, setOpen] = useState(false)
  const resume = useResumeReviewRun(run.id)
  if (!canPause(run)) return null
  if (run.paused)
    return (
      <Tooltip label={`${pausedText(run.paused)}. Resume brings automatic rounds back.`} withArrow openDelay={300}>
        <Button size="compact-xs" variant="default" leftSection={<TbPlayerPlay size={12} />} loading={resume.isPending}
          onClick={() => resume.mutate(undefined, {
            onSuccess: () => notifications.show({ color: 'gray', message: 'Automatic review rounds resumed.' }),
          })}
          data-testid="review-queue-resume">
          Resume
        </Button>
      </Tooltip>
    )
  return (
    <>
      <Modal opened={open} onClose={() => setOpen(false)} title={<Text fw={700}>Pause automatic re-review?</Text>} size="md">
        {open && <PauseForm runId={run.id} onDone={() => setOpen(false)} />}
      </Modal>
      <Tooltip label="New commits stop starting review rounds on this pull request until it is resumed" withArrow openDelay={300}>
        <Button size="compact-xs" variant="default" leftSection={<TbPlayerPause size={12} />} onClick={() => setOpen(true)}
          data-testid="review-queue-pause">
          Pause
        </Button>
      </Tooltip>
    </>
  )
}
