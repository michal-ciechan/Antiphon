import { Anchor, Box, Group, Paper, SegmentedControl, Stack, Text, UnstyledButton } from '@mantine/core'
import { useMediaQuery } from '@mantine/hooks'
import { useState } from 'react'
import { Link } from 'react-router'
import { MergedRuleChanges } from './MergedRuleChanges'
import { DismissedBar, RuleChangeDetail } from './RuleChangeDetail'
import { STAGE_TEXT, byDisputes, scopeText, stageOf, statusText, type DismissedWeek, type RuleChange, type RuleChangeAction,
  type Stage } from './ruleChange'

type Act = (c: RuleChange, action: RuleChangeAction, text?: string) => void

function Row({ c, open, onOpen }: { c: RuleChange; open: boolean; onOpen: () => void }) {
  const status = statusText(c)
  const n = c.disputes.length
  return (
    <UnstyledButton w="100%" onClick={onOpen} px={6} py={5} mb={2} aria-current={open} data-testid={`rule-change-${c.id}`}
      style={{ borderRadius: 4, background: open ? 'var(--mantine-color-dark-5)' : undefined,
        borderLeft: `3px solid var(--mantine-color-${STAGE_TEXT[stageOf(c)].color}-6)` }}>
      <Text size="xs" fw={500} lineClamp={2}>{c.summary}</Text>
      <Group gap={6} mt={2} wrap="nowrap">
        <Text size="10px" ff="monospace" c="gray.4" style={{ whiteSpace: 'nowrap' }}>{c.checkId ?? 'no check'}</Text>
        <Text size="10px" lh={1.5} c="dimmed" truncate>{c.checkTitle}</Text>
        {status && <Text size="10px" fw={600} c={`${STAGE_TEXT[stageOf(c)].color}.4`} ml="auto" style={{ whiteSpace: 'nowrap' }}>{status}
        </Text>}
      </Group>
      <Group gap={8} mt={2} wrap="nowrap" justify="space-between">
        <Text size="10px" lh={1.5} c="dimmed" truncate>{n > 0 ? `${n} dispute${n === 1 ? '' : 's'}`
          : 'an instruction in a reply'} · for {scopeText(c)}</Text>
        <DismissedBar c={c} />
      </Group>
    </UnstyledButton>
  )
}

/** A list on the left and the chosen change on the right; on a phone the change opens under its row. */
function TwoPanes({ items, stages, now, busy, onAct, none }: { items: RuleChange[]; stages: Stage[]; now: number; busy?: string | null; onAct: Act
  none: string }) {
  const phone = useMediaQuery('(max-width: 62em)', false)
  const [openId, setOpenId] = useState<string | null>(null)
  const groups = stages.map((stage) => ({ stage, list: items.filter((c) => stageOf(c) === stage).sort(byDisputes) }))
    .filter((g) => g.list.length > 0)
  const all = groups.flatMap((g) => g.list)
  const open = all.find((c) => c.id === openId) ?? (phone ? undefined : all[0])
  if (all.length === 0) return <Paper withBorder p="md" radius="md"><Text size="sm" c="dimmed" ta="center">{none}</Text></Paper>
  return (
    <Box style={{ display: 'grid', gridTemplateColumns: phone ? 'minmax(0, 1fr)' : '400px minmax(0, 1fr)', gap: 12, alignItems: 'start' }}>
      <Paper withBorder radius="md" p={6}>
        {groups.map(({ stage, list }) => (
          <Box key={stage} mb={6}>
            <Group gap={6} wrap="nowrap" py={2}>
              <Text size="xs" fw={700} tt="uppercase" c={STAGE_TEXT[stage].color === 'gray' ? 'dimmed' : `${STAGE_TEXT[stage].color}.4`}
                style={{ letterSpacing: 0.8 }}>{STAGE_TEXT[stage].title}</Text>
              <Text size="xs" c="dimmed">{list.length}</Text>
            </Group>
            {list.map((c) => (
              <Box key={c.id}>
                <Row c={c} open={open?.id === c.id} onOpen={() => setOpenId(phone && openId === c.id ? null : c.id)} />
                {phone && open?.id === c.id && <Box px={6} py={8}><RuleChangeDetail c={c} now={now} busy={busy === c.id} onAct={onAct} /></Box>}
              </Box>
            ))}
          </Box>
        ))}
      </Paper>
      {!phone && open && <Paper withBorder radius="md" p="sm"><RuleChangeDetail key={open.id} c={open} now={now}
        busy={busy === open.id} onAct={onAct} /></Paper>}
    </Box>
  )
}

type Tab = 'suggested' | 'merged' | 'unused'

/**
 * Changes to the checks that disputes suggest. Antiphon tests each one and opens its pull request by itself; a person can step in at any
 * point. Merged ones are kept apart, with what happened to the check since. The caller does the actions.
 */
export function RuleChanges({ items, total = items.length, weeks, now, busy, onAct }: { items: RuleChange[]; total?: number; weeks: DismissedWeek[]
  now: number; busy?: string | null; onAct: Act }) {
  const [tab, setTab] = useState<Tab>('suggested')
  const count = (...stages: Stage[]) => items.filter((c) => stages.includes(stageOf(c))).length
  const needsYou = count('needs-you')
  return (
    <Stack gap="sm">
      <Group gap={10} wrap="wrap">
        <Text fw={700} size="lg">Rule changes</Text>
        <SegmentedControl size="xs" value={tab} onChange={(v) => setTab(v as Tab)} aria-label="Which rule changes" data={[
          { value: 'suggested', label: `Suggested ${count('needs-you', 'antiphon')}` }, { value: 'merged', label: `Merged ${count('merged')}` },
          { value: 'unused', label: `Not used ${count('unused')}` },
        ]} />
        {tab === 'suggested' && <Text size="xs" c="dimmed">
          {needsYou === 0 ? 'None needs you.' : `${needsYou} need${needsYou === 1 ? 's' : ''} you.`} Antiphon tests each one on old reviews
          and opens the pull request by itself.</Text>}
        {total > items.length && <Text size="xs" c="dimmed">Only the newest {items.length} of {total} are here.</Text>}
        <Anchor component={Link} size="xs" to="/reviews/policy" ml="auto">Review policy</Anchor>
      </Group>
      {tab === 'suggested' && <TwoPanes items={items} stages={['needs-you', 'antiphon']} now={now} busy={busy} onAct={onAct}
        none="No suggestions. They appear when a person wins a dispute, or asks for a rule in a reply." />}
      {tab === 'merged' && <MergedRuleChanges items={items.filter((c) => stageOf(c) === 'merged')} weeks={weeks} now={now} onAct={onAct} />}
      {tab === 'unused' && <TwoPanes items={items} stages={['unused']} now={now} onAct={onAct} none="None was dismissed or failed its test." />}
    </Stack>
  )
}
