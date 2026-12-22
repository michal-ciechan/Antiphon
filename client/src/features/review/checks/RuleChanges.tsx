import { Alert, Anchor, Badge, Box, Button, Group, Paper, Stack, Text, Textarea, Tooltip, UnstyledButton } from '@mantine/core'
import { useMediaQuery } from '@mantine/hooks'
import { useState, type ReactNode } from 'react'
import { TbChevronDown, TbChevronRight, TbGitPullRequest, TbPencil, TbX } from 'react-icons/tb'
import { PrRef } from '../../../shared/PrRef'
import { CodeHostThreadLink } from '../components/CodeHostThreadLink'
import { DiffHunk } from '../components/DiffHunk'
import { PersonChip } from '../components/PersonChip'
import { SectionLabel } from '../components/SectionLabel'
import { fmtAgo } from '../reviewFormat'
import { CheckLink } from './CheckLink'
import {
  KIND_TEXT, STAGE_TEXT, byDisputes, scopeText, stageOf, statusText, type RuleChange, type RuleChangeAction, type Stage,
} from './ruleChange'

function DismissedBar({ c, w = 44 }: { c: RuleChange; w?: number }) {
  if (!c.raised) return null
  const share = (c.dismissed ?? 0) / c.raised
  return (
    <Tooltip label={`In the last 90 days: raised ${c.raised} times, dismissed ${c.dismissed ?? 0} times`}>
      <Group gap={4} wrap="nowrap" style={{ flex: 'none' }}>
        <Box w={w} h={4} bg="dark.5" style={{ borderRadius: 2 }}>
          <Box h={4} w={`${share * 100}%`}
            style={{ borderRadius: 2, background: `var(--mantine-color-${share >= 0.5 ? 'danger'
              : share >= 0.25 ? 'warning' : 'gray'}-6)` }} />
        </Box>
        <Text size="10px" c="dimmed" style={{ whiteSpace: 'nowrap' }}>{c.dismissed ?? 0} of {c.raised} dismissed</Text>
      </Group>
    </Tooltip>
  )
}

function Row({ c, open, onOpen }: { c: RuleChange; open: boolean; onOpen: () => void }) {
  const status = statusText(c)
  const n = c.disputes?.length ?? 0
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

function Detail({ c, now, onAct }: { c: RuleChange; now: number; onAct: (c: RuleChange, action: RuleChangeAction,
  text?: string) => void }) {
  const [text, setText] = useState<string | null>(null)
  const stage = stageOf(c)
  const disputes = c.disputes ?? []
  const r = c.replay
  return (
    <Stack gap="sm" data-testid="rule-change-detail">
      <Box>
        <Group justify="space-between" gap={8} wrap="wrap">
          <Group gap={6} wrap="wrap">
            {c.checkId && <Text size="xs" ff="monospace"><CheckLink checkId={c.checkId} title={c.checkTitle} /></Text>}
            <Text size="xs" c="dimmed">{c.checkTitle}</Text>
            <Badge size="xs" variant="light" color="cyan" tt="none">{KIND_TEXT[c.kind] ?? c.kind}</Badge>
            <DismissedBar c={c} w={70} />
          </Group>
          {stage === 'waiting' && (
            <Group gap={6}>
              <Button size="compact-sm" fz="xs" leftSection={<TbGitPullRequest size={13} />} disabled={text !== null}
                onClick={() => onAct(c, 'pull-request')}>Open a pull request</Button>
              <Button size="compact-sm" fz="xs" variant="default" leftSection={<TbPencil size={13} />}
                onClick={() => setText(text === null ? (c.patchText ?? '') : null)}>{text === null ? 'Edit' : 'Cancel'}</Button>
              <Button size="compact-sm" fz="xs" variant="subtle" color="gray" leftSection={<TbX size={13} />}
                onClick={() => onAct(c, 'dismiss')}>Dismiss</Button>
            </Group>
          )}
          {stage !== 'waiting' && c.pullRequestNumber && (
            <Group gap={4}><TbGitPullRequest size={12} />
              <PrRef repo={c.layerRepo ?? c.repo} number={c.pullRequestNumber} url={c.pullRequestUrl} dimmed={false} /></Group>
          )}
        </Group>
        <Text fw={700} size="md" mt={4} lh={1.3}>{c.summary}</Text>
        <Text size="xs" c="dimmed">For {scopeText(c)} · suggested {fmtAgo(c.createdAt, now)}</Text>
      </Box>
      {c.problem && <Alert color="warning" variant="light" p={6}><Text size="xs">{c.problem}</Text></Alert>}
      <Box>
        <SectionLabel>Why</SectionLabel>
        <Text size="sm" lh={1.45}>{c.why}</Text>
      </Box>
      <Box>
        <SectionLabel right={c.filePath ? <Text size="10px" lh={1.5} ff="monospace" c="dimmed" truncate>{c.filePath}</Text>
          : undefined}>The change</SectionLabel>
        {text === null ? c.patchText && <DiffHunk hunk={c.patchText} /> : (
          <>
            <Textarea autosize minRows={4} aria-label="The change" value={text} onChange={(e) => setText(e.currentTarget.value)}
              styles={{ input: { fontFamily: 'monospace', fontSize: 11 } }} />
            <Button size="compact-xs" mt={6} disabled={!text.trim()}
              onClick={() => { onAct(c, 'edit', text); setText(null) }}>Save the change</Button>
          </>
        )}
      </Box>
      <Box>
        <SectionLabel>Tried on old reviews</SectionLabel>
        {r ? (
          <Text size="xs">
            <Text span inherit fw={600} c="success.4">{r.falseAlarmsGone} of {r.falseAlarms} false alarms gone</Text>
            {' · '}
            <Text span inherit fw={600} c={r.realLost > 0 ? 'danger.4' : 'success.4'}>
              {r.realLost === 0 ? `all ${r.real} real problems still found` : `${r.realLost} of ${r.real} real problems missed`}</Text>
          </Text>
        ) : <Text size="xs" c="dimmed">Not yet. It runs when the pull request opens.</Text>}
      </Box>
      <Box>
        <SectionLabel right={<Text size="xs" c="dimmed">{disputes.length}</Text>}>Disputes that led to it</SectionLabel>
        {disputes.length === 0 && <Text size="xs" c="dimmed">None: a person asked for it in a reply.</Text>}
        {disputes.map((d) => (
          <Box key={`${d.repo}-${d.prNumber}-${d.findingKey}`} py={5} style={{ borderTop: '1px solid var(--mantine-color-dark-5)' }}>
            <Group gap={6} wrap="nowrap">
              <PersonChip login={d.login} displayName={d.name} size="xs" />
              <PrRef repo={d.repo} number={d.prNumber} />
              <Text size="xs" truncate flex={1} miw={0} title={d.title}>
                <Text span inherit ff="monospace" c="dimmed">{d.findingKey}</Text> {d.title}
              </Text>
              <Text size="10px" fw={600} c={d.won === 'person' ? 'success.4' : 'gray.5'} style={{ whiteSpace: 'nowrap' }}>
                {d.won === 'person' ? 'dropped' : 'stood'}</Text>
              <Text size="10px" c="dimmed" style={{ whiteSpace: 'nowrap' }}>{fmtAgo(d.at, now)}</Text>
              <CodeHostThreadLink url={d.threadUrl} />
            </Group>
            <Text size="xs" c="gray.4" fs="italic" pl={24}>“{d.said}”</Text>
          </Box>
        ))}
      </Box>
    </Stack>
  )
}

/**
 * Changes to the checks that disputes suggest: what would change, how often people dismissed the check, and which disputes led to it.
 * The caller does the actions.
 */
export function RuleChanges({ items, now,
  onAct }: { items: RuleChange[]; now: number; onAct: (c: RuleChange, action: RuleChangeAction, text?: string) => void }) {
  const phone = useMediaQuery('(max-width: 62em)', false)
  const [openId, setOpenId] = useState<string | null>(null)
  const [showDone, setShowDone] = useState(false)
  const sorted = [...items].sort(byDisputes)
  const of = (stage: Stage) => sorted.filter((c) => stageOf(c) === stage)
  const first = of('waiting')[0] ?? of('open')[0]
  const open = sorted.find((c) => c.id === openId) ?? (phone ? undefined : first)
  const checks = new Set(items.filter((c) => stageOf(c) === 'waiting').map((c) => c.checkId)).size
  const group = (stage: Stage): ReactNode => {
    const list = of(stage)
    if (list.length === 0) return null
    const folded = stage === 'done' && !showDone
    const label = (
      <Group gap={4} wrap="nowrap" py={2}>
        {stage === 'done' && (folded ? <TbChevronRight size={12} /> : <TbChevronDown size={12} />)}
        <Text size="xs" fw={700} tt="uppercase" c={STAGE_TEXT[stage].color === 'gray' ? 'dimmed' : `${STAGE_TEXT[stage].color}.4`}
          style={{ letterSpacing: 0.8 }}>{STAGE_TEXT[stage].title}</Text>
        <Text size="xs" c="dimmed">{list.length}</Text>
      </Group>
    )
    return (
      <Box key={stage} mb={6}>
        {stage === 'done' ? <UnstyledButton w="100%" aria-expanded={!folded} onClick={() => setShowDone((o) => !o)}>{label}
        </UnstyledButton> : label}
        {!folded && list.map((c) => (
          <Box key={c.id}>
            <Row c={c} open={open?.id === c.id} onOpen={() => setOpenId(phone && openId === c.id ? null : c.id)} />
            {phone && open?.id === c.id && <Box px={6} py={8}><Detail key={c.id} c={c} now={now} onAct={onAct} /></Box>}
          </Box>
        ))}
      </Box>
    )
  }
  return (
    <Stack gap="sm">
      <Group gap={8} align="baseline" wrap="wrap">
        <Text fw={700} size="lg">Suggested rule changes</Text>
        <Text size="xs" c="dimmed">
          {of('waiting').length === 0 ? 'Nothing is waiting.'
            : `${of('waiting').length} waiting, on ${checks} ${checks === 1 ? 'check'
              : 'checks'}.`} Nothing changes until a pull request is merged.
        </Text>
        <Anchor size="xs" href="/reviews/policy" ml={phone ? 0 : 'auto'}>Review policy</Anchor>
      </Group>
      {items.length === 0 ? (
        <Paper withBorder p="md" radius="md">
          <Text size="sm" c="dimmed" ta="center">
            No suggestions. They appear when a person wins a dispute, or asks for a rule in a reply.
          </Text></Paper>
      ) : (
        <Box style={{ display: 'grid', gridTemplateColumns: phone ? 'minmax(0, 1fr)' : '400px minmax(0, 1fr)', gap: 12,
          alignItems: 'start' }}>
          <Paper withBorder radius="md" p={6}>{group('waiting')}{group('open')}{group('done')}</Paper>
          {!phone && open && <Paper withBorder radius="md" p="sm"><Detail key={open.id} c={open} now={now} onAct={onAct} /></Paper>}
        </Box>
      )}
    </Stack>
  )
}
