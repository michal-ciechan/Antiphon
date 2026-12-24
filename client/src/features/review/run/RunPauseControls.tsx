import { Alert, Button, Group, Menu, Modal, Select, Stack, Text, Textarea, Tooltip } from '@mantine/core'
import { notifications } from '@mantine/notifications'
import { useState } from 'react'
import { TbChevronDown, TbPlayerPause, TbPlayerPlay, TbRefreshDot } from 'react-icons/tb'
import type { ReviewRunSummaryDto } from '../../../api/reviewEngine'
import { ReviewProblemText } from '../components/ReviewProblem'
import { reviewProblem, notifyReviewError } from '../reviewErrors'
import { fmtAgo, shortSha } from '../reviewFormat'
import { FINISHED_STATUSES } from '../runs/runFilters'
import { canPause, fmtUntil, type GateRoundRights, gateRoundRefusal, MAX_PAUSE_REASON, newCommitsText, pausedText, untilChoices } from './runPause'
import { useChangeReviewPause, useRequestReviewRound } from '../useReview'
import { ActionMenu } from '../../../shared/ActionMenu'

type PauseAction = 'pause' | 'resume'

function PauseForm({ runId, action, onDone }: { runId: string; action: PauseAction; onDone: () => void }) {
  const change = useChangeReviewPause(runId, action)
  const pausing = action === 'pause'
  const Icon = pausing ? TbPlayerPause : TbPlayerPlay
  const [reason, setReason] = useState('')
  // GitHub #297: an optional auto-resume time, from presets worked out when the form opens.
  const [choices] = useState(() => untilChoices(Date.now()))
  const [resume, setResume] = useState('never')
  const until = choices.find((c) => c.value === resume)?.until ?? null
  const problem = change.error ? reviewProblem(change.error, `The review API refused to ${action} the run.`) : null
  return (
    <form
      onSubmit={(e) => {
        e.preventDefault()
        change.mutate({ reason: reason.trim() || null, until }, {
          onSuccess: () => {
            notifications.show({
              color: 'gray',
              message: !pausing ? 'Automatic review rounds resumed.' : until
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
          description={`Optional. ${pausing ? 'Shown on the run, in the queue and on the pull request.' : 'Recorded in the decision and shown on the pull request.'} ${reason.length}/${MAX_PAUSE_REASON}`}
          placeholder={pausing ? 'Pairing on it. Review after the refactor.' : 'Refactor complete. Ready for review.'}
          autosize
          minRows={2}
          maxRows={6}
          maxLength={MAX_PAUSE_REASON}
          data-autofocus
          data-testid={`review-${action}-reason`}
          value={reason}
          onChange={(e) => setReason(e.currentTarget.value)}
        />
        {pausing && (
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
        )}
        {problem && (
          <Alert color="danger" variant="light" p={8} title={<Text size="xs" fw={700}>{pausing ? 'Not paused' : 'Not resumed'}</Text>} data-testid={`review-${action}-error`}>
            <ReviewProblemText problem={problem} />
          </Alert>
        )}
        <Text size="xs" c="dimmed">
          {pausing ? (
            <>Pushes stop starting review rounds on this pull request. "Review latest changes" still reviews the current head, and the pause
              stays until someone resumes it (here or with <code>/antiphon resume</code>) or its auto-resume time comes.</>
          ) : 'New commits will start review rounds again according to the trigger policy.'}
        </Text>
        <Group justify="flex-end" gap="xs">
          <Button size="xs" variant="subtle" color="gray" onClick={onDone}>
            Cancel
          </Button>
          <Button size="xs" type="submit" loading={change.isPending} leftSection={<Icon size={14} />} data-testid={`review-${action}-submit`}>
            {pausing ? 'Pause' : 'Resume'} automatic rounds
          </Button>
        </Group>
      </Stack>
    </form>
  )
}

export function PauseDialog({ runId, action, onClose }: { runId: string; action: PauseAction; onClose: () => void }) {
  const title = action === 'pause' ? 'Pause automatic re-review?' : 'Resume automatic re-review?'
  return (
    <Modal opened onClose={onClose} title={<Text fw={700}>{title}</Text>} size="md">
      <PauseForm runId={runId} action={action} onDone={onClose} />
    </Modal>
  )
}

/** CARD-2540: "Pause auto re-review", which asks for an optional reason. */
export function PauseButton({ run }: { run: ReviewRunSummaryDto }) {
  const [open, setOpen] = useState(false)
  if (!canPause(run) || run.paused) return null
  return (
    <>
      {open && <PauseDialog runId={run.id} action="pause" onClose={() => setOpen(false)} />}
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
export function ReviewLatestButton({ run, gate = null, size = 'xs' }: { run: ReviewRunSummaryDto; gate?: GateRoundRights | null; size?: 'xs' | 'compact-xs' }) {
  const round = useRequestReviewRound(run.id)
  if (!run.behindHeadSha || FINISHED_STATUSES.includes(run.status)) return null
  const refusal = gateRoundRefusal(gate)
  const what = gate
    ? `Decides the open gate as Another round, as you: a review round on the current head (${shortSha(run.behindHeadSha)})`
    : `Starts a review round on the current head (${shortSha(run.behindHeadSha)})`
  const button = (
    <Button
      size={size}
      leftSection={<TbRefreshDot size={size === 'xs' ? 14 : 12} />}
      loading={round.isPending}
      disabled={!!refusal}
      onClick={(event) => {
        event.stopPropagation()
        round.mutate({ expectedGateId: gate?.id }, { onError: (error) => notifyReviewError('Review latest changes failed', error) })
      }}
      data-testid="review-run-review-latest"
    >
      Review latest changes
    </Button>
  )
  return (
    <Tooltip label={`${newCommitsText(run)}. ${refusal ?? what}${!refusal && run.paused ? '; automatic rounds stay paused' : ''}`} withArrow multiline w={320}
      openDelay={300}>
      {refusal ? <span onClick={(event) => event.stopPropagation()}>{button}</span> : button}
    </Tooltip>
  )
}

/** CARD-2540: the paused banner: who paused automatic rounds, why and since when, the new commits waiting, and Resume. */
export function PausedBanner({ run, now }: { run: ReviewRunSummaryDto; now: number }) {
  const [open, setOpen] = useState(false)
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
          <>
            {open && <PauseDialog runId={run.id} action="resume" onClose={() => setOpen(false)} />}
            <Button size="compact-xs" variant="light" color="yellow" leftSection={<TbPlayerPlay size={12} />}
              onClick={() => setOpen(true)} data-testid="review-run-resume">
              Resume
            </Button>
          </>
        )}
      </Group>
    </Alert>
  )
}

/** Both author and reviewer rows use the same dialog as the run page. */
export function QueuePauseAction({ run }: { run: ReviewRunSummaryDto }) {
  if (!canPause(run)) return null
  const action = run.paused ? 'resume' : 'pause'
  // Discard the draft if a live refresh changes the action while the menu or dialog is open.
  return <QueuePauseMenu key={action} runId={run.id} action={action} />
}

function QueuePauseMenu({ runId, action }: { runId: string; action: PauseAction }) {
  const [open, setOpen] = useState(false)
  const Icon = action === 'pause' ? TbPlayerPause : TbPlayerPlay
  return (
    <>
      <ActionMenu position="bottom-end" withinPortal>
        <Menu.Target>
          <Button size="compact-xs" variant="default" rightSection={<TbChevronDown size={12} />}>
            Automatic rounds
          </Button>
        </Menu.Target>
        <Menu.Dropdown>
          <Menu.Item leftSection={<Icon size={14} />} onClick={() => setOpen(true)} data-testid={`review-queue-${action}`}>
            {action === 'pause' ? 'Pause' : 'Resume'}
          </Menu.Item>
        </Menu.Dropdown>
      </ActionMenu>
      {open && <PauseDialog runId={runId} action={action} onClose={() => setOpen(false)} />}
    </>
  )
}
