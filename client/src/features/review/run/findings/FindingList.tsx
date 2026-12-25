import { Badge, Box, Button, Collapse, Group, Paper, Stack, Text, TextInput, Tooltip, UnstyledButton } from '@mantine/core'
import { useState, type KeyboardEvent, type ReactNode } from 'react'
import { TbArrowBackUp, TbChevronDown, TbChevronRight, TbCloudOff, TbMessage2X, TbTool, TbX } from 'react-icons/tb'
import type { ReviewFindingDto, ReviewHost } from '../../../../api/reviewEngine'
import { CodeHostThreadLink } from '../../components/CodeHostThreadLink'
import { SyncBadge } from '../../components/ReviewBadges'
import { ACTION_META, FINDING_STATUS_META, REASON_META, SEVERITY_META } from '../../reviewMeta'
import { BLOCKER_CLEAR_REASONS, type Draft, type Drafts } from './drafts'
import { FixProgressMark } from './FixProgress'
import { PlainCode } from './PlainCode'
import type { ListGroup } from './meaningGroups'
import { isBlocking, isUnsettled, type Ruling, type Rulings } from './rulings'
import classes from './Findings.module.css'

/** Who is looking: the person who decides rules on each finding, the author answers it, anyone else reads. */
export type ListRole = 'decider' | 'author' | 'reader'

/** One click for the usual reasons to let a blocker go; anything else is typed. */
function WhyLetGo({ onPick, onCancel }: { onPick: (r: Ruling) => void; onCancel: () => void }) {
  const [other, setOther] = useState<string | null>(null)
  return (
    <Box mt={4} pl={30} onClick={(e) => e.stopPropagation()} data-testid="why-let-go">
      <Text size="10px" c="dimmed" mb={2}>It stops the merge, so say why you let it go:</Text>
      <Group gap={4}>
        {BLOCKER_CLEAR_REASONS.map((reason) => (
          <Button key={reason} size="compact-xs" fz={11} variant="light" color="gray" onClick={() => onPick({ verdict: 'drop', reason })}>
            {REASON_META[reason].label}
          </Button>
        ))}
        {other === null && <Button size="compact-xs" fz={11} variant="light" color="gray" onClick={() => setOther('')}>Other…</Button>}
        <Button size="compact-xs" fz={11} variant="subtle" color="gray" onClick={onCancel}>Cancel</Button>
      </Group>
      {other !== null && (
        <Group gap={4} mt={4} wrap="nowrap">
          <TextInput size="xs" flex={1} autoFocus aria-label="Why you let it go" placeholder="Your reason" value={other}
            onChange={(e) => setOther(e.currentTarget.value)} />
          <Button size="compact-sm" color="success" disabled={!other.trim()}
            onClick={() => onPick({ verdict: 'drop', reason: 'AcceptedRisk', text: other.trim() })}>Let go</Button>
        </Group>
      )}
    </Box>
  )
}

interface RowButton { label: string; hint: string; color: string; icon: ReactNode; on: boolean; click: () => void; testId: string }

function RowButtons({ options }: { options: RowButton[] }) {
  return (
    <Stack gap={3} w={options[1].label.length > 7 ? 82 : 72} style={{ flex: 'none' }}>
      {options.map((o) => (
        <Tooltip key={o.label} label={o.hint} openDelay={400} position="right" withinPortal>
          <Button size="compact-xs" fz={11} h={19} px={5} fullWidth justify="flex-start" styles={{ section: { marginInlineEnd: 5 } }}
            leftSection={o.icon} color={o.color} variant={o.on ? 'filled' : 'default'}
            aria-pressed={o.on} data-testid={o.testId} onClick={(e) => { e.stopPropagation(); o.click() }}>
            {o.label}
          </Button>
        </Tooltip>
      ))}
    </Stack>
  )
}

export function FindingList({ groups, answered, selectedId, onSelect, host, role, rulings, onRule, drafts, onDraft, footer, detail, settles }: {
  groups: ListGroup[]
  /** Findings that already have an answer: folded into one line. */
  answered: ReviewFindingDto[]
  selectedId: string | null
  onSelect: (id: string) => void
  host?: ReviewHost
  role: ListRole
  rulings: Rulings
  onRule: (f: ReviewFindingDto, ruling: Ruling | undefined) => void
  drafts: Drafts
  onDraft: (id: string, draft: Draft | undefined) => void
  /** Disputes this decision itself settles, by key: letting one go needs no reason, the author's is recorded. */
  settles?: ReadonlySet<string>
  footer?: ReactNode
  /** On a phone the open finding shows under its row. */
  detail?: (f: ReviewFindingDto) => ReactNode
}) {
  const [asking, setAsking] = useState<string | null>(null)
  const [showDone, setShowDone] = useState(false)
  const [folded, setFolded] = useState<Record<string, boolean>>({})
  const ruled = groups.flatMap((g) => g.items).filter((f) => rulings[f.id])
  const done = [...ruled, ...answered]
  const unsent = answered.filter((f) => f.syncState === 'Failed')

  const row = (f: ReviewFindingDto) => {
    const ruling = rulings[f.id]
    const d = drafts[f.id]
    const m = SEVERITY_META[f.severity]
    const askWhy = isBlocking(f) && !settles?.has(f.key)
    const rule = (r: Ruling | undefined) => { setAsking(null); onRule(f, r) }
    const buttons = !isUnsettled(f) ? null : role === 'decider' && !ruling ? [
      { label: 'Fix', hint: 'It must be fixed before this can merge', color: 'danger', icon: <TbTool size={11} />, on: false,
        testId: `rule-fix-${f.key}`, click: () => rule({ verdict: 'fix' }) },
      { label: 'Let go', hint: askWhy ? 'Not needed for this merge: asks why' : 'Not needed: closed as an accepted risk',
        color: 'success', icon: <TbX size={11} />,
        on: asking === f.id, testId: `rule-drop-${f.key}`,
        click: () => (askWhy ? setAsking(asking === f.id ? null : f.id) : rule({ verdict: 'drop' })) },
    ] : role === 'author' && f.syncState !== 'Pending' ? [
      { label: 'Will fix', hint: 'Say you will fix it', color: 'active', icon: <TbTool size={11} />,
        on: d?.action === 'WillFix' || (!d && f.status === 'WillFix'), testId: `answer-fix-${f.key}`,
        click: () => onDraft(f.id, d?.action === 'WillFix' ? undefined : { action: 'WillFix', text: '' }) },
      { label: 'Disagree', hint: 'Opens the finding, so you can say why', color: 'danger', icon: <TbMessage2X size={11} />,
        on: d?.action === 'Dispute' || (!d && f.status === 'Disputed'),
        testId: `answer-dispute-${f.key}`, click: () => {
          onDraft(f.id, d?.action === 'Dispute' ? undefined : { action: 'Dispute', text: '' })
          if (selectedId !== f.id) onSelect(f.id)
        } },
    ] : null
    const state = d && !(role === 'author' && ['WillFix', 'Dispute'].includes(d.action))
      ? { label: ACTION_META[d.action].label, color: ACTION_META[d.action].color }
      : f.status !== 'Open' && !(role === 'author' && f.status === 'WillFix') ? FINDING_STATUS_META[f.status] : null
    return (
      <Box key={f.id}>
        <UnstyledButton component="div" role="button" tabIndex={0} w="100%" className={classes.row} aria-current={selectedId === f.id}
          data-testid={`review-finding-${f.key}`}
          style={{ borderLeft: `3px solid var(--mantine-color-${m.color}-6)`, opacity: ruling || !isUnsettled(f) ? 0.75 : 1 }}
          onClick={() => onSelect(f.id)}
          onKeyDown={(e: KeyboardEvent) => {
            if (e.target === e.currentTarget && (e.key === 'Enter' || e.key === ' ')) { e.preventDefault(); onSelect(f.id) }
          }}>
          <Group gap={6} wrap="nowrap" align="flex-start">
            <Text size="xs" ff="monospace" c="dimmed" w={24} style={{ flex: 'none' }}>{f.key}</Text>
            <Box flex={1} miw={0}>
              <Text size="xs" fw={500} lineClamp={2} title={f.title}><PlainCode>{f.title}</PlainCode></Text>
              <Group gap={6} mt={2} wrap="nowrap">
                <Text size="10px" c={`${m.color}.4`} fw={700} tt="uppercase">{m.label}</Text>
                {f.flags.length > 0 && <Text size="10px" c="red.4" style={{ whiteSpace: 'nowrap' }}>{f.flags.join(' ')}</Text>}
                {state && <Text size="10px" fw={600} c={`${state.color === 'gray' || state.color === 'dark' ? 'gray' : state.color}.4`}
                  style={{ whiteSpace: 'nowrap' }}>{state.label}</Text>}
                <FixProgressMark finding={f} />
                <Text size="10px" lh={1.5} c="dimmed" ff="monospace" truncate title={f.filePath}>{f.filePath.split('/').pop()}
                  {f.lineStart !== null ? `:${f.lineStart}` : ''}</Text>
                <CodeHostThreadLink url={f.externalThreadUrl} host={host} testId={`review-finding-${f.key}-thread`} />
                {f.syncState === 'Failed' || f.syncState === 'Pending' ? <SyncBadge state={f.syncState} issue={f.syncIssue} /> : null}
              </Group>
            </Box>
            {buttons && <RowButtons options={buttons} />}
            {ruling && (
              <Tooltip label="Undo this ruling">
                <Button size="compact-xs" fz={11} h={19} px={6} variant="light" color={ruling.verdict === 'fix' ? 'danger' : 'success'}
                  rightSection={<TbArrowBackUp size={11} />}
                  onClick={(e) => { e.stopPropagation(); rule(undefined) }} data-testid={`rule-undo-${f.key}`}>
                  {ruling.verdict === 'fix' ? 'fix' : 'let go'}
                </Button>
              </Tooltip>
            )}
          </Group>
          {asking === f.id && <WhyLetGo onPick={rule} onCancel={() => setAsking(null)} />}
        </UnstyledButton>
        {detail && selectedId === f.id
          && <Box px={6} py={8} mb={6} style={{ borderLeft: `3px solid var(--mantine-color-${m.color}-6)` }}>{detail(f)}</Box>}
      </Box>
    )
  }

  return (
    <Paper withBorder radius="md" p={6} data-testid="finding-list">
      {groups.map((g) => {
        const items = g.items.filter((f) => !rulings[f.id])
        if (items.length === 0) return null
        return (
          <Box key={g.key} mb={6}>
            <Tooltip label={g.hint} openDelay={300} position="top-start">
              <UnstyledButton w="100%" onClick={() => setFolded((o) => ({ ...o, [g.key]: !o[g.key] }))} aria-expanded={!folded[g.key]}
                data-testid={`finding-group-${g.key}`}>
                <Group gap={4} wrap="nowrap" py={2}>
                  {folded[g.key] ? <TbChevronRight size={12} /> : <TbChevronDown size={12} />}
                  <Text size="xs" fw={700} tt="uppercase" c={g.color === 'gray' ? 'dimmed' : `${g.color}.4`}
                    style={{ letterSpacing: 0.8, whiteSpace: 'nowrap' }}>{g.title}</Text>
                  <Text size="xs" c="dimmed">{items.length}</Text>
                  <Text size="10px" lh={1.5} c="dimmed" truncate ml="auto">{g.hint}</Text>
                </Group>
              </UnstyledButton>
            </Tooltip>
            {!folded[g.key] && items.map(row)}
          </Box>
        )
      })}
      {groups.length === 0 && done.length === 0 && <Text size="sm" c="dimmed" ta="center" py="md">No findings on this run.</Text>}
      {done.length > 0 && (
        <Box style={{ borderTop: '1px solid var(--mantine-color-dark-5)' }} pt={4}>
          <UnstyledButton w="100%" onClick={() => setShowDone((o) => !o)} aria-expanded={showDone} data-testid="finding-group-done">
            <Group gap={4} wrap="nowrap">
              {showDone ? <TbChevronDown size={12} /> : <TbChevronRight size={12} />}
              <Text size="xs" fw={700} tt="uppercase" c="dimmed" style={{ letterSpacing: 0.8 }}>Decided</Text>
              <Text size="xs" c="dimmed">{done.length}</Text>
              {!showDone && (
                <Group gap={3} ml={4} wrap="wrap">
                  {done.map((f) => {
                    const r = rulings[f.id]
                    const label = r ? (r.verdict === 'fix' ? 'must be fixed'
                      : `let go${r.reason ? `: ${r.text ?? REASON_META[r.reason].label.toLowerCase()}` : ''}`)
                        : FINDING_STATUS_META[f.status].label
                    return (
                      <Tooltip key={f.id} label={`${f.key} ${label} · ${f.title}`} multiline maw={300}>
                        <Badge size="xs" radius="sm" tt="none" variant={r ? 'light' : 'outline'}
                          color={r ? (r.verdict === 'fix' ? 'danger' : 'success') : 'gray'}>{f.key}</Badge>
                      </Tooltip>
                    )
                  })}
                </Group>
              )}
              {unsent.length > 0 && !showDone && (
                <Tooltip label={`${unsent.map((f) => f.key).join(', ')}: the reply is not on the code host yet`}>
                  <Group gap={2} ml="auto" wrap="nowrap" c="danger.4"><TbCloudOff size={12} />
                    <Text size="10px" style={{ whiteSpace: 'nowrap' }}>{unsent.length} not sent</Text></Group>
                </Tooltip>
              )}
              <Text size="10px" c="active.4" ml={unsent.length > 0 && !showDone ? 6 : 'auto'}>{showDone ? 'hide' : 'show'}</Text>
            </Group>
          </UnstyledButton>
          <Collapse in={showDone} pt={4}>{done.map(row)}</Collapse>
        </Box>
      )}
      {footer}
    </Paper>
  )
}
