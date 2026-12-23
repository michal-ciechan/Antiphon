import { Box, Group, Text, Tooltip } from '@mantine/core'
import { TbAlertTriangleFilled, TbCheck, TbMinus } from 'react-icons/tb'
import type { Step, StepState } from './runMove'
import classes from './runNext.module.css'

const COLOR: Record<StepState, string> = {
  done: 'var(--mantine-color-success-5)',
  now: 'var(--mantine-color-active-4)',
  bad: 'var(--mantine-color-orange-5)',
  skip: 'var(--mantine-color-dark-2)',
  later: 'var(--mantine-color-dark-3)',
}

const STATE_WORD: Record<StepState, string> = { done: 'done', now: 'now', bad: 'needs attention', skip: 'skipped', later: 'later' }

function Mark({ state }: { state: StepState }) {
  const color = COLOR[state]
  if (state === 'bad') return <TbAlertTriangleFilled size={13} color={color} style={{ flexShrink: 0 }} />
  return (
    <Box className={state === 'now' ? classes.markNow : classes.mark}
      style={{ borderColor: color, background: state === 'done' ? color : 'transparent' }}>
      {state === 'done' && <TbCheck size={9} strokeWidth={4} color="var(--mantine-color-dark-8)" />}
      {state === 'skip' && <TbMinus size={8} strokeWidth={4} color={color} />}
      {state === 'now' && <Box className={classes.dot} style={{ background: color }} />}
    </Box>
  )
}

/** Steps on one line, joined by a rule that is solid up to where things stand. Narrow screens name only the steps that matter now. */
export function StepTrack({ steps, label, narrow = false }: { steps: Step[]; label: string; narrow?: boolean }) {
  return (
    <Group gap={0} wrap="nowrap" role="list" aria-label={label} style={{ minWidth: 0 }}>
      {steps.map((s, i) => {
        const named = !narrow || s.state === 'now' || s.state === 'bad'
        return (
          <Group key={s.name} gap={0} wrap="nowrap" role="listitem"
            aria-label={`${s.name}: ${STATE_WORD[s.state]}${s.note ? `, ${s.note}` : ''}`}
            style={{ minWidth: 0 }}>
            {i > 0 && <Box className={classes.rule}
              style={{ background: s.state === 'later' ? 'var(--mantine-color-dark-4)' : 'var(--mantine-color-dark-2)' }} />}
            <Tooltip label={`${s.name}: ${s.note || STATE_WORD[s.state]}`} openDelay={200}>
              <Group gap={5} wrap="nowrap">
                <Mark state={s.state} />
                {named && (
                  <Text size="xs" fw={s.state === 'now' ? 700 : 500} c={s.state === 'later' || s.state === 'skip' ? 'dimmed' : undefined}
                    style={{ whiteSpace: 'nowrap' }}>
                    {s.name}
                    {s.note && (s.state === 'done' || s.state === 'bad' || (s.state === 'now' && !narrow)) &&
                      <Text span size="xs" fw={400} c={s.state === 'bad' ? 'orange.4' : 'dimmed'}> {s.note}</Text>}
                  </Text>
                )}
              </Group>
            </Tooltip>
          </Group>
        )
      })}
    </Group>
  )
}
