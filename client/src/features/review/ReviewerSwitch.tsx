import { ActionIcon, Box, Group, Menu, Text, Tooltip, UnstyledButton } from '@mantine/core'
import { useElementSize } from '@mantine/hooks'
import { useState } from 'react'
import { TbCheck, TbChevronDown, TbChevronLeft, TbChevronRight } from 'react-icons/tb'
import { Link } from 'react-router'
import type { NodeExecutionDto } from '../../api/reviewEngine'
import { NODE_STATUS_META } from './reviewMeta'
import { isReviewer, reviewersBeside } from './reviewersBeside'
import { fmtCost, fmtDuration } from './reviewFormat'
import classes from './ReviewerSwitch.module.css'

/** "concurrency: 1 finding (major)" without the name the switch already shows. */
const said = (n: NodeExecutionDto) => {
  const summary = n.summary?.split('\n')[0] ?? ''
  return summary.startsWith(`${n.itemKey}: `) ? summary.slice(n.itemKey!.length + 2) : summary
}

const Dot = ({ n }: { n: NodeExecutionDto }) => (
  <Box w={8} h={8} style={{ borderRadius: 8, flexShrink: 0, background: NODE_STATUS_META[n.status].hex }} role="img"
    aria-label={NODE_STATUS_META[n.status].label} />
)

/** The reviewers of this round side by side, so another reviewer's transcript is one click away. Folds into a menu when narrow. */
export function ReviewerSwitch({ nodes, current, to }: {
  nodes: readonly NodeExecutionDto[]; current: NodeExecutionDto; to: (executionId: string) => string
}) {
  const { ref, width } = useElementSize()
  const [now] = useState(() => Date.now())
  const { round, rounds } = reviewersBeside(nodes, current)
  if (!isReviewer(current) || (round.length < 2 && rounds.length < 2)) return null
  const at = round.findIndex((n) => n.id === current.id)
  const facts = (n: NodeExecutionDto) => [n.model, fmtDuration(n.startedAt, n.completedAt, now),
    fmtCost(n.costUsd)].filter(Boolean).join(' · ')
  const narrow = width > 0 && width < Math.max(560, round.length * 150)
  const roundLinks = rounds.length > 1 && (
    <Group gap={2} wrap="nowrap" role="group" aria-label={`Rounds of ${current.itemKey}`}>
      <Text size="xs" fz={11} c="dimmed" mr={2}>Round</Text>
      {rounds.map((n) => (
        <UnstyledButton key={n.id} component={Link} to={to(n.id)} className={classes.round} data-current={n.id === current.id || undefined}
          aria-current={n.id === current.id ? 'page' : undefined} title={said(n)}>
          <Text size="xs">{n.iteration}</Text>
        </UnstyledButton>
      ))}
    </Group>
  )
  const step = (by: number) => {
    const next = round[(at + by + round.length) % round.length]
    return (
      <Tooltip label={next.itemKey}>
        <ActionIcon component={Link} to={to(next.id)} variant="default" size="md"
          aria-label={`${by < 0 ? 'Previous' : 'Next'} reviewer, ${next.itemKey}`}>
          {by < 0 ? <TbChevronLeft size={14} /> : <TbChevronRight size={14} />}
        </ActionIcon>
      </Tooltip>
    )
  }
  return (
    <Box ref={ref} component="nav" aria-label="Reviewers of this round" data-testid="reviewer-switch">
      {narrow ? (
        <Group gap={6} wrap="wrap">
          {round.length > 1 && (
            <Group gap={4} wrap="nowrap" style={{ flex: '1 1 220px', minWidth: 0 }}>
              {step(-1)}
              <Menu width="target" shadow="md">
                <Menu.Target>
                  <UnstyledButton className={classes.reviewer} style={{ flex: 1 }}>
                    <Group gap={6} wrap="nowrap">
                      <Dot n={current} />
                      <Text size="xs" fw={600} truncate>{current.itemKey}</Text>
                      <Text size="xs" fz={11} c="dimmed"
                        style={{ whiteSpace: 'nowrap', marginLeft: 'auto' }}>{at + 1} of {round.length}</Text>
                      <TbChevronDown size={12} style={{ flexShrink: 0 }} />
                    </Group>
                  </UnstyledButton>
                </Menu.Target>
                <Menu.Dropdown>
                  {round.map((n) => (
                    <Menu.Item key={n.id} component={Link} to={to(n.id)} leftSection={<Dot n={n} />}
                      rightSection={n.id === current.id ? <TbCheck size={12} /> : null}>
                      <Text size="xs" fw={600}>{n.itemKey}</Text>
                      <Text size="xs" fz={11} c="dimmed">{said(n) || facts(n)}</Text>
                    </Menu.Item>
                  ))}
                </Menu.Dropdown>
              </Menu>
              {step(1)}
            </Group>
          )}
          {roundLinks}
        </Group>
      ) : (
        <Group gap="sm" wrap="nowrap" align="center">
          <Group gap={6} wrap="nowrap" style={{ flex: 1, minWidth: 0 }}>
            {round.map((n) => (
              <UnstyledButton key={n.id} component={Link} to={to(n.id)} className={classes.reviewer}
                data-current={n.id === current.id || undefined}
                aria-current={n.id === current.id ? 'page' : undefined} title={[said(n), facts(n)].filter(Boolean).join('\n')}>
                <Group gap={6} wrap="nowrap">
                  <Dot n={n} />
                  <Text size="xs" fw={600} truncate>{n.itemKey}</Text>
                  <Text size="xs" fz={11} c="dimmed" style={{ whiteSpace: 'nowrap', marginLeft: 'auto' }}>{facts(n)}</Text>
                </Group>
                <Text size="xs" fz={11} c="dimmed" truncate>{said(n) || NODE_STATUS_META[n.status].label}</Text>
              </UnstyledButton>
            ))}
          </Group>
          {roundLinks}
        </Group>
      )}
    </Box>
  )
}
