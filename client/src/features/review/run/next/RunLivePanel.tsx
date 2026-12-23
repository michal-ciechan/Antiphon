import { ActionIcon, Anchor, Box, Button, Group, Paper, Text, Tooltip } from '@mantine/core'
import { useMediaQuery } from '@mantine/hooks'
import { useState } from 'react'
import { TbAlertTriangle, TbCheck, TbClock, TbEye, TbHierarchy3, TbPlayerPause, TbPlayerPlay, TbPlayerStop } from 'react-icons/tb'
import { Link } from 'react-router'
import type { ReviewRunDetailDto } from '../../../../api/reviewEngine'
import { ModelBadges } from '../../components/ReviewBadges'
import { fmtCost, fmtDuration, fmtTokens } from '../../reviewFormat'
import { transcriptPagePath } from '../../transcriptLink'
import { useNow } from '../../useNow'
import { PauseDialog } from '../RunPauseControls'
import { canPause } from '../runPause'
import { extrasOf } from './runExtras'
import { currentReviewers, roundStepsOf, secondsText, timeLeft, type LiveReviewer, type Step } from './runMove'
import classes from './runNext.module.css'

const BAR: Record<Step['state'], string> = {
  done: 'var(--mantine-color-success-6)', now: 'var(--mantine-color-active-5)', bad: 'var(--mantine-color-danger-5)',
  later: 'var(--mantine-color-dark-4)', skip: 'var(--mantine-color-dark-4)',
}

function FiveSteps({ steps, narrow }: { steps: Step[]; narrow: boolean }) {
  const now = steps.find((s) => s.state === 'now')
  return (
    <Box>
      <Box role="list" aria-label="Steps of this round"
        style={{ display: 'grid', gridTemplateColumns: 'repeat(5, minmax(0, 1fr))', gap: narrow ? 4 : 10 }}>
        {steps.map((s) => (
          <Box key={s.name} role="listitem" aria-label={`${s.name}: ${s.state === 'now' ? 'now' : s.state}${s.note ? `, ${s.note}` : ''}`}>
            <Box h={4} className={s.state === 'now' ? classes.live : undefined} style={{ borderRadius: 2, background: BAR[s.state] }} />
            {!narrow && (
              <Group gap={6} mt={4} wrap="nowrap">
                <Text size="xs" fw={s.state === 'now' ? 700 : 500} c={s.state === 'later' ? 'dimmed' : undefined} truncate>{s.name}</Text>
                {s.note && <Text size="xs" c="dimmed" style={{ whiteSpace: 'nowrap' }}>{s.note}</Text>}
              </Group>
            )}
          </Box>
        ))}
      </Box>
      {narrow && now && <Text size="xs" mt={4}><b>{now.name}</b>
        <Text span size="xs" c="dimmed">step {steps.indexOf(now) + 1} of 5{now.note && `, ${now.note}`}</Text></Text>}
    </Box>
  )
}

const elapsed = (r: LiveReviewer, now: number) =>
  r.startedAt ? Math.max(0, ((r.completedAt ? Date.parse(r.completedAt) : now) - Date.parse(r.startedAt)) / 1000) : 0

/** Fast enough or not, at a glance: the bar is the time so far, the tick is what it usually takes. */
function TimeBar({ r, scale, now }: { r: LiveReviewer; scale: number; now: number }) {
  const spent = elapsed(r, now)
  const slow = !r.completedAt && r.usualSeconds !== null && spent > r.usualSeconds * 1.5
  const color = r.status === 'Failed' ? 'danger-5' : r.completedAt ? 'success-7' : slow ? 'orange-5' : 'active-5'
  return (
    <Tooltip label={r.usualSeconds ? `${fmtDuration(r.startedAt, r.completedAt, now)}, usually ${secondsText(r.usualSeconds)}`
      : fmtDuration(r.startedAt, r.completedAt, now)}>
      <Box pos="relative" h={8} style={{ background: 'var(--mantine-color-dark-5)', borderRadius: 2 }}>
        <Box h={8} style={{ width: `${Math.max(1, Math.min(100, (spent / scale) * 100))}%`, background: `var(--mantine-color-${color})`,
          borderRadius: 2 }} />
        {r.usualSeconds && <Box pos="absolute" top={-3} h={14} w={2} bg="gray.4"
          style={{ left: `${Math.min(99, (r.usualSeconds / scale) * 100)}%` }} />}
      </Box>
    </Tooltip>
  )
}

function StateIcon({ r }: { r: LiveReviewer }) {
  if (r.status === 'Failed') return <TbAlertTriangle size={14} color="var(--mantine-color-danger-4)" />
  if (r.status === 'Succeeded') return <TbCheck size={14} color="var(--mantine-color-success-5)" />
  if (r.status === 'Running') return <Box className={classes.live} w={8} h={8} m={3} bg="active.4" style={{ borderRadius: '50%' }} />
  return <TbClock size={14} color="var(--mantine-color-dimmed)" />
}

function Reviewer({ r, runId, scale, now, narrow }: { r: LiveReviewer; runId: string; scale: number; now: number; narrow: boolean }) {
  const running = r.status === 'Running'
  const time = <Text size="xs" ff="monospace" ta="right" style={{ whiteSpace: 'nowrap' }}>
    {fmtDuration(r.startedAt, r.completedAt, now)}</Text>
  const watch = (
    <Tooltip label={running ? 'Watch it work' : 'Read what it did'}>
      <ActionIcon component={Link} to={transcriptPagePath(runId, r.id)} size="sm" variant="subtle" color="gray"
        aria-label={`Transcript of ${r.name}`}>
        <TbEye size={14} />
      </ActionIcon>
    </Tooltip>
  )
  if (narrow)
    return (
      <Box py={6} style={{ borderTop: '1px solid var(--mantine-color-dark-5)' }} data-testid="live-reviewer">
        <Group gap={6} wrap="nowrap">
          <StateIcon r={r} />
          <Text size="sm" fw={600} truncate style={{ flex: 1 }}>{r.name}</Text>
          {r.model && <ModelBadges models={[r.model]} max={1} />}{time}{watch}
        </Group>
        <Box my={4}><TimeBar r={r} scale={scale} now={now} /></Box>
        <Text size="xs" c="dimmed">{r.says}</Text>
      </Box>
    )
  return (
    <Box py={3} data-testid="live-reviewer" style={{
      display: 'grid', gridTemplateColumns: '16px minmax(80px, 130px) 64px minmax(120px, 1fr) 40px minmax(180px, 2fr) 92px 24px', gap: 10,
        alignItems: 'center',
      borderTop: '1px solid var(--mantine-color-dark-5)',
    }}>
      <StateIcon r={r} />
      <Text size="sm" fw={600} truncate>{r.name}</Text>
      <Box>{r.model && <ModelBadges models={[r.model]} max={1} />}</Box>
      <TimeBar r={r} scale={scale} now={now} />
      {time}
      <Text size="xs" c={running ? undefined : 'dimmed'} truncate title={r.says}>{r.says}</Text>
      <Text size="xs" c="dimmed" ta="right" style={{ whiteSpace: 'nowrap' }}>{fmtTokens(r.tokens)} · {fmtCost(r.costUsd)}</Text>
      {watch}
    </Box>
  )
}

function leftText(run: ReviewRunDetailDto, now: number): { text: string; why: string } {
  const left = timeLeft(run, now, extrasOf(run).usualRoundSeconds)
  if (left.kind === 'left') return { text: `about ${secondsText(left.seconds)} left`, why: 'A guess from how long earlier rounds took' }
  if (left.kind === 'late') return { text: `taking longer than usual (${secondsText(left.usualSeconds)})`,
    why: 'Earlier rounds were done by now' }
  return { text: 'no guess yet for the time left', why: 'There is no earlier round to compare with' }
}

/** Suggestion `run-live`: the round in five plain steps, each reviewer as it works, and pause and stop at hand. */
export function RunLivePanel({ run, onStop }: { run: ReviewRunDetailDto; onStop: () => void }) {
  const now = useNow(10_000)
  const narrow = useMediaQuery('(max-width: 640px)', false)
  const [dialog, setDialog] = useState<'pause' | 'resume' | null>(null)
  const reviewers = currentReviewers(run)
  const scale = Math.max(60, ...reviewers.map((r) => Math.max(elapsed(r, now), r.usualSeconds ?? 0))) * 1.05
  const left = leftText(run, now)
  const started = run.iterations.at(-1)?.startedAt ?? run.startedAt
  return (
    <Paper withBorder radius="md" px="sm" py={8} data-testid="run-live-panel">
      <Group justify="space-between" gap="xs" mb={8} wrap="wrap">
        <Text size="sm">
          <b>Round {run.round}</b> <Text span size="xs" c="dimmed">running for {fmtDuration(started, null, now)}, </Text>
          <Tooltip label={left.why}>
            <Text span size="xs" c="dimmed" style={{ textDecoration: 'underline dotted', textUnderlineOffset: 3 }}>
              {left.text}</Text></Tooltip>
        </Text>
        <Group gap={6}>
          <Anchor component={Link} to={`/reviews/${encodeURIComponent(run.id)}?tab=workflow&graph=fullscreen`} size="xs" mr={4}>
            <TbHierarchy3 size={13} style={{ verticalAlign: -2 }} /> Full graph
          </Anchor>
          {canPause(run) && (
            <Tooltip label={run.paused ? 'Let new commits start rounds again' : 'This round finishes; new commits start no more'}>
              <Button size="compact-xs" variant="default"
                leftSection={run.paused ? <TbPlayerPlay size={12} /> : <TbPlayerPause size={12} />}
                onClick={() => setDialog(run.paused ? 'resume' : 'pause')}>
                {run.paused ? 'Resume' : 'Pause'}
              </Button>
            </Tooltip>
          )}
          <Tooltip label="Stops the reviewers and closes this review; asks first">
            <Button size="compact-xs" variant="default" leftSection={<TbPlayerStop size={12} />} onClick={onStop}>Stop</Button>
          </Tooltip>
        </Group>
      </Group>
      <FiveSteps steps={roundStepsOf(run, now)} narrow={narrow} />
      {reviewers.length > 0 && (
        <Box mt={8}>{reviewers.map((r) => <Reviewer key={r.id} r={r} runId={run.id} scale={scale} now={now} narrow={narrow} />)}</Box>
      )}
      {dialog && <PauseDialog runId={run.id} action={dialog} onClose={() => setDialog(null)} />}
    </Paper>
  )
}
