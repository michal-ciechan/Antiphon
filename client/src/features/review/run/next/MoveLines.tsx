import { Badge, Box, Group, Popover, Text, UnstyledButton } from '@mantine/core'
import { gateReasonsOf } from '../../checks/gateReasonsOf'
import { GateReasonList } from '../../checks/GateReasons'
import { fmtAgo } from '../../reviewFormat'
import type { Move, MoveBy } from './runMove'
import classes from './runNext.module.css'

const COLOR: Record<MoveBy, string> = {
  you: 'pink', team: 'grape', person: 'gray', author: 'warning', antiphon: 'active', checks: 'cyan', stopped: 'danger', done: 'gray',
}

/** Why a person is needed, behind one word: the list is long and only matters to whoever decides. */
function Why({ move, runId }: { move: Move; runId: string }) {
  const reasons = move.gate ? gateReasonsOf(move.gate.reasons, move.gate.reasonDetails) : []
  if (reasons.length === 0) return null
  return (
    <Popover width={360} position="bottom-start" withArrow shadow="md">
      <Popover.Target>
        <UnstyledButton fz="xs" c="active.3" style={{ textDecoration: 'underline dotted', textUnderlineOffset: 3 }}
          data-testid="run-move-why">
          {reasons.length} {reasons.length === 1 ? 'reason' : 'reasons'}
        </UnstyledButton>
      </Popover.Target>
      <Popover.Dropdown p="xs">
        <Text size="xs" fw={700} mb={4}>Why a person is needed</Text>
        <GateReasonList reasons={reasons} runId={runId} color="gray.3" />
      </Popover.Dropdown>
    </Popover>
  )
}

/** Whose move it is, one line each. Two lines when Antiphon works while a person is also needed. */
export function MoveLines({ moves, runId, now }: { moves: Move[]; runId: string; now: number }) {
  return (
    <Box data-testid="run-moves">
      {moves.map((m) => (
        <Group key={`${m.by}:${m.who}`} gap={8} wrap="nowrap" align="flex-start" py={1}>
          <Badge size="sm" radius="sm" variant={m.by === 'you' ? 'filled' : 'light'} color={COLOR[m.by]} style={{ flexShrink: 0 }} mt={1}
            leftSection={m.by === 'antiphon' ? <Box className={classes.live} w={6} h={6} bg="active.4" style={{ borderRadius: '50%' }} />
              : undefined}>
            {m.who}
          </Badge>
          <Text size="sm" lh={1.4} component="div">
            {m.text} <Why move={m} runId={runId} />
            {m.since && <Text span size="xs" c="dimmed" style={{ whiteSpace: 'nowrap' }}> · {fmtAgo(m.since, now)}</Text>}
          </Text>
        </Group>
      ))}
    </Box>
  )
}
