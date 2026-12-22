import { Box, Button, Group, Paper, Stack, Table, Text, Tooltip, UnstyledButton, useComputedColorScheme } from '@mantine/core'
import { useElementSize, useMediaQuery } from '@mantine/hooks'
import { useState } from 'react'
import { TbArrowDownRight, TbArrowRight, TbArrowUpRight, TbChevronDown, TbChevronRight, TbClock } from 'react-icons/tb'
import { PrRef } from '../../../shared/PrRef'
import { RuleChangeDetail } from './RuleChangeDetail'
import { effectOf, percent, scopeText, type Outcome, type RuleChange, type RuleChangeAction } from './ruleChange'

/** One week of findings, over every check: how many were raised and how many people dismissed. */
export interface DismissedWeek extends Outcome {
  start: string
}

const WEEK = 7 * 24 * 60 * 60_000
/** Validated (dataviz validate_palette) in StatsTrend against the same card surfaces. */
const LINE = { light: '#257de0', dark: '#338ced' } as const
const day = (iso: string) => new Date(iso).toLocaleDateString('en-GB', { day: 'numeric', month: 'short', timeZone: 'UTC' })
const month = (iso: string) => new Date(iso).toLocaleDateString('en-GB', { month: 'long', year: 'numeric', timeZone: 'UTC' })

const EFFECT = {
  better: { icon: TbArrowDownRight, color: 'success', says: 'Dismissed less often since' },
  worse: { icon: TbArrowUpRight, color: 'danger', says: 'Dismissed more often since' },
  same: { icon: TbArrowRight, color: 'gray', says: 'About the same since' },
  early: { icon: TbClock, color: 'gray', says: 'Too early to say: fewer than 5 findings before or since' },
} as const

function Effect({ c, fit }: { c: RuleChange; fit: boolean }) {
  const kind = effectOf(c)
  const { icon: Icon, color, says } = EFFECT[kind]
  const n = (o?: Outcome) => (o ? `${o.dismissed} of ${o.raised}` : 'not known')
  return (
    <Tooltip label={`${says}. 30 days before: ${n(c.before)} dismissed. Since: ${n(c.since)}.`}>
      <Group gap={4} wrap="nowrap" w={fit ? undefined : 112}>
        <Icon size={14} color={`var(--mantine-color-${color}-5)`} style={{ flex: 'none' }} />
        <Text size="xs" c={kind === 'early' ? 'dimmed' : undefined} style={{ whiteSpace: 'nowrap' }}>
          {kind === 'early' || !c.before || !c.since ? 'too early' : `${percent(c.before)} → ${percent(c.since)}`}
        </Text>
      </Group>
    </Tooltip>
  )
}

/** The share of findings people dismissed, week by week, with a mark under each week in which a change was merged. */
function DismissedTrend({ weeks, items }: { weeks: DismissedWeek[]; items: RuleChange[] }) {
  const { ref, width } = useElementSize()
  const [at, setAt] = useState<number | null>(null)
  const color = LINE[useComputedColorScheme('dark')]
  const W = width || 600
  const [left, right, top, plot] = [34, 40, 8, 64]
  const share = weeks.map((w) => (w.raised ? w.dismissed / w.raised : 0))
  const max = Math.max(0.1, Math.ceil(Math.max(...share) * 10) / 10)
  const band = (W - left - right) / weeks.length
  const x = (i: number) => left + band * (i + 0.5)
  const y = (v: number) => top + plot * (1 - v / max)
  const merged = weeks.map((w) => items.filter((c) => c.mergedAt && Date.parse(c.mergedAt) >= Date.parse(w.start)
    && Date.parse(c.mergedAt) < Date.parse(w.start) + WEEK))
  const says = (i: number) => `Week of ${day(weeks[i].start)}: ${percent(weeks[i])} dismissed (${weeks[i].dismissed} of ${weeks[i].raised})${
    merged[i].length ? `. Merged: ${merged[i].map((c) => c.checkId ?? 'new check').join(', ')}` : ''}`
  const last = weeks.length - 1
  return (
    <Box ref={ref}>
      <Text size="xs" c={at === null ? 'dimmed' : undefined} mih={18} aria-live="polite" data-testid="dismissed-readout">
        {at === null ? 'All checks, per week. A diamond is a week in which a change was merged.' : says(at)}</Text>
      <svg width={W} height={top + plot + 36} role="img" aria-label="Share of findings dismissed, per week" style={{ display: 'block' }}>
        {[0, max].map((v) => (
          <g key={v}>
            <line x1={left} x2={W - right} y1={y(v)} y2={y(v)} stroke="var(--mantine-color-default-border)" />
            <text x={left - 5} y={y(v) + 3} textAnchor="end" fontSize={10} fill="var(--mantine-color-dimmed)">{Math.round(v * 100)}%</text>
          </g>
        ))}
        {at !== null && <line x1={x(at)} x2={x(at)} y1={top} y2={top + plot + 14} stroke="var(--mantine-color-dimmed)" />}
        <polyline points={share.map((v, i) => `${x(i)},${y(v)}`).join(' ')} fill="none" stroke={color} strokeWidth={2}
          strokeLinejoin="round" strokeLinecap="round" />
        <circle cx={x(at ?? last)} cy={y(share[at ?? last])} r={4} fill={color} stroke="var(--mantine-color-body)" strokeWidth={2} />
        <text x={x(last) + 8} y={y(share[last]) + 4} fontSize={11} fontWeight={600} fill="var(--mantine-color-text)">{percent(weeks[last])}</text>
        {merged.map((list, i) => list.length > 0 && (
          <g key={weeks[i].start}>
            <rect x={x(i) - 3.5} y={top + plot + 8} width={7} height={7} transform={`rotate(45 ${x(i)} ${top + plot + 11.5})`}
              fill="var(--mantine-color-dimmed)" />
            {list.length > 1 && <text x={x(i) + 8} y={top + plot + 15} fontSize={10} fill="var(--mantine-color-dimmed)">{list.length}</text>}
          </g>
        ))}
        <text x={left} y={top + plot + 32} fontSize={10} fill="var(--mantine-color-dimmed)">{day(weeks[0].start)}</text>
        <text x={W - right} y={top + plot + 32} textAnchor="end" fontSize={10} fill="var(--mantine-color-dimmed)">{day(weeks[last].start)}</text>
        {weeks.map((w, i) => (
          <rect key={w.start} x={left + i * band} y={0} width={band} height={top + plot + 20} fill="transparent" tabIndex={0} aria-label={says(i)}
            style={{ outline: 'none' }} onPointerEnter={() => setAt(i)} onPointerLeave={() => setAt(null)} onFocus={() => setAt(i)}
            onBlur={() => setAt(null)} />
        ))}
      </svg>
    </Box>
  )
}

function WeekTable({ weeks }: { weeks: DismissedWeek[] }) {
  return (
    <Table fz="xs" verticalSpacing={2}>
      <Table.Thead><Table.Tr><Table.Th>Week of</Table.Th><Table.Th ta="right">Raised</Table.Th><Table.Th ta="right">Dismissed</Table.Th>
        <Table.Th ta="right">Share</Table.Th></Table.Tr></Table.Thead>
      <Table.Tbody>
        {weeks.map((w) => <Table.Tr key={w.start}><Table.Td>{day(w.start)}</Table.Td><Table.Td ta="right">{w.raised}</Table.Td>
          <Table.Td ta="right">{w.dismissed}</Table.Td><Table.Td ta="right">{percent(w)}</Table.Td></Table.Tr>)}
      </Table.Tbody>
    </Table>
  )
}

/** Every merged change, newest first, with what happened to its check since, and the trend over all checks. */
export function MergedRuleChanges({ items, weeks, now, onAct }: { items: RuleChange[]; weeks: DismissedWeek[]; now: number
  onAct: (c: RuleChange, action: RuleChangeAction, text?: string) => void }) {
  const phone = useMediaQuery('(max-width: 62em)', false)
  const [openId, setOpenId] = useState<string | null>(null)
  const [table, setTable] = useState(false)
  if (items.length === 0) return <Paper withBorder p="md" radius="md"><Text size="sm" c="dimmed" ta="center">Nothing merged yet.</Text></Paper>
  const when = (c: RuleChange) => c.mergedAt ?? c.createdAt
  const sorted = [...items].sort((a, b) => Date.parse(when(b)) - Date.parse(when(a)))
  const months = [...new Set(sorted.map((c) => month(when(c))))]
  const effects = sorted.map(effectOf)
  const n = (kind: string) => effects.filter((e) => e === kind).length
  return (
    <Stack gap="sm">
      {weeks.length > 1 && (
        <Paper withBorder radius="md" p="sm">
          <Group justify="space-between" wrap="nowrap" align="flex-start">
            <Text size="sm" fw={600}>Share of findings people dismissed</Text>
            <Button size="compact-xs" variant="subtle" onClick={() => setTable((t) => !t)}>{table ? 'Show chart' : 'Show table'}</Button>
          </Group>
          {table ? <WeekTable weeks={weeks} /> : <DismissedTrend weeks={weeks} items={items} />}
        </Paper>
      )}
      <Paper withBorder radius="md" p={6}>
        <Text size="xs" c="dimmed" px={6} py={2}>
          Since the merge: {n('better')} dismissed less often, {n('same')} about the same, {n('worse')} more often, {n('early')} too early to say.
        </Text>
        {months.map((name, index) => {
          const list = sorted.filter((c) => month(when(c)) === name)
          return (
            <Box key={name} mb={4}>
              <Group gap={6} px={6} py={4} wrap="nowrap">
                <Text size="xs" fw={700} tt="uppercase" c="dimmed" style={{ letterSpacing: 0.8 }}>{name}</Text>
                <Text size="xs" c="dimmed">{list.length}</Text>
                {index === 0 && !phone && (
                  <Group gap={10} ml="auto" wrap="nowrap">
                    {[['Where', 170], ['Dismissed', 112], ['Merged by', 90], ['Pull request', 130]].map(([label, w]) => (
                      <Text key={label} size="xs" c="dimmed" w={w}>{label}</Text>
                    ))}
                  </Group>
                )}
              </Group>
              {list.map((c) => {
                const open = openId === c.id
                const by = c.mergedBy ?? 'Antiphon'
                const pr = c.pullRequestNumber && <PrRef repo={c.layerRepo ?? c.repo} number={c.pullRequestNumber} url={c.pullRequestUrl} />
                return (
                  <Box key={c.id} style={{ borderTop: '1px solid var(--mantine-color-dark-5)' }} data-testid={`merged-${c.id}`}>
                    <Group gap={10} px={6} py={5} wrap={phone ? 'wrap' : 'nowrap'} style={{ rowGap: 2 }}>
                      <UnstyledButton onClick={() => setOpenId(open ? null : c.id)} aria-expanded={open}
                        style={{ flex: phone ? '1 0 100%' : 1, minWidth: 0 }}>
                        <Group gap={8} wrap="nowrap">
                          {open ? <TbChevronDown size={12} style={{ flex: 'none' }} /> : <TbChevronRight size={12} style={{ flex: 'none' }} />}
                          <Text size="xs" c="dimmed" w={44} style={{ flex: 'none', whiteSpace: 'nowrap' }}>{day(when(c))}</Text>
                          {!phone && <Text size="xs" ff="monospace" w={66} style={{ flex: 'none' }}>{c.checkId ?? 'new'}</Text>}
                          <Text size="xs" fw={500} truncate={!phone} miw={0}>{c.summary}</Text>
                        </Group>
                      </UnstyledButton>
                      {phone && <Text size="xs" ff="monospace" pl={20}>{c.checkId ?? 'new'}</Text>}
                      {!phone && <Text size="xs" c="dimmed" w={170} truncate>{scopeText(c)}</Text>}
                      <Effect c={c} fit={!!phone} />
                      <Text size="xs" c="dimmed" w={phone ? undefined : 90} truncate title={`Merged by ${by}`}>{by}</Text>
                      <Box w={phone ? undefined : 130} pl={phone ? 20 : 0}>{pr}</Box>
                    </Group>
                    {open && <Box px={phone ? 6 : 26} py={8}><RuleChangeDetail c={c} now={now} onAct={onAct} /></Box>}
                  </Box>
                )
              })}
            </Box>
          )
        })}
      </Paper>
    </Stack>
  )
}
