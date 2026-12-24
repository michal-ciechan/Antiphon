import { Alert, Badge, Box, Button, Group, Stack, Text, Textarea, Tooltip } from '@mantine/core'
import { useState } from 'react'
import { TbCheck, TbCircle, TbCircleCheckFilled, TbGitPullRequest, TbPencil, TbX } from 'react-icons/tb'
import { PrRef } from '../../../shared/PrRef'
import { CodeHostThreadLink } from '../components/CodeHostThreadLink'
import { DiffHunk } from '../components/DiffHunk'
import { PersonChip } from '../components/PersonChip'
import { SectionLabel } from '../components/SectionLabel'
import { fmtAgo } from '../reviewFormat'
import { CheckLink } from './CheckLink'
import { KIND_TEXT, patchHunk, reached, scopeText, splitPatch, stageOf, type RuleChange, type RuleChangeAction, type RuleChangeReplay } from './ruleChange'

export function DismissedBar({ c, w = 44 }: { c: RuleChange; w?: number }) {
  if (!c.raised) return null
  const share = c.dismissed / c.raised
  return (
    <Tooltip label={`In the last 90 days: raised ${c.raised} times, dismissed ${c.dismissed} times`}>
      <Group gap={4} wrap="nowrap" style={{ flex: 'none' }}>
        <Box w={w} h={4} bg="dark.5" style={{ borderRadius: 2 }}>
          <Box h={4} w={`${share * 100}%`}
            style={{ borderRadius: 2, background: `var(--mantine-color-${share >= 0.5 ? 'danger'
              : share >= 0.25 ? 'warning' : 'gray'}-6)` }} />
        </Box>
        <Text size="10px" c="dimmed" style={{ whiteSpace: 'nowrap' }}>{c.dismissed} of {c.raised} dismissed</Text>
      </Group>
    </Tooltip>
  )
}

/** Suggested, tested, in a pull request, merged: how far one change is. */
function Steps({ c, now }: { c: RuleChange; now: number }) {
  const at = reached(c)
  const says = ['Suggested', c.replay || at > 1 ? 'Tested' : c.status === 'evaluating' ? 'Being tested' : 'Test', 'Pull request',
    stageOf(c) === 'unused' ? 'Not used' : 'Merged']
  return (
    <Group gap={6} wrap="wrap" data-testid="rule-change-steps">
      {says.map((label, i) => {
        const done = i <= at
        const pr = i === 2 && c.pullRequestNumber
        return (
          <Group key={label} gap={4} wrap="nowrap">
            {i > 0 && <Box w={18} h={2} bg={done ? 'gray.6' : 'dark.4'} />}
            {done ? <TbCircleCheckFilled size={13} color="var(--mantine-color-success-5)" />
              : <TbCircle size={13} color="var(--mantine-color-dimmed)" />}
            <Text size="xs" c={done ? undefined : 'dimmed'}>{label}</Text>
            {pr && <PrRef repo={c.layerRepo ?? c.repo} number={pr} url={c.pullRequestUrl} />}
            {i === 3 && c.mergedAt && <Text size="xs" c="dimmed">{fmtAgo(c.mergedAt, now)} by {c.mergedBy ?? 'Antiphon'}</Text>}
          </Group>
        )
      })}
    </Group>
  )
}

/** What the change does to the old reviews it was tried on. */
function Replay({ r }: { r: RuleChangeReplay }) {
  const lost = r.realLost > 0 ? `${r.realLost}${r.real ? ` of ${r.real}` : ''} real problem${(r.real ?? r.realLost) === 1 ? '' : 's'} missed`
    : r.real ? `all ${r.real} real problems still found` : 'no real problem missed'
  const parts = [
    r.cases > 0 && { good: r.casesFixed === r.cases, says: r.cases === 1
      ? `the review it came from goes ${r.casesFixed ? 'right' : 'wrong'} with it` : `${r.casesFixed === r.cases ? `all ${r.cases}` : `${r.casesFixed} of the ${r.cases}`} reviews it came from go right with it` },
    r.falseAlarms > 0 && { good: true, says: `${r.falseAlarmsGone} of ${r.falseAlarms} false alarms gone` },
    r.falseAlarmsNew > 0 && { good: false, says: `${r.falseAlarmsNew} new false alarm${r.falseAlarmsNew === 1 ? '' : 's'}` },
    { good: r.realLost === 0, says: lost },
  ].filter((p) => !!p)
  return (
    <Text size="xs">
      {parts.map((p, i) => <span key={p.says}>{i > 0 && ' · '}<Text span inherit fw={600} c={p.good ? 'success.4' : 'danger.4'}>{p.says}</Text></span>)}
    </Text>
  )
}

const WON = { person: { says: 'dropped', color: 'success.4' }, antiphon: { says: 'stood', color: 'gray.5' } }

/** One suggested change: how far it is, why, the change, its test on old reviews and the disputes behind it. */
export function RuleChangeDetail({ c, now, busy = false, onAct }: { c: RuleChange; now: number; busy?: boolean
  onAct: (c: RuleChange, action: RuleChangeAction, text?: string) => void }) {
  const [text, setText] = useState<string | null>(null)
  const { head, body } = splitPatch(c)
  const editing = text !== null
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
          <Group gap={6}>
            {c.mayApprove && (
              <Button size="compact-sm" fz="xs" leftSection={<TbCheck size={13} />} disabled={editing} loading={busy}
                onClick={() => onAct(c, 'approve')}>Approve and merge</Button>
            )}
            {c.mayOpenPullRequest && (
              <Button size="compact-sm" fz="xs" variant="default" leftSection={<TbGitPullRequest size={13} />} disabled={editing || busy}
                onClick={() => onAct(c, 'pull-request')}>Open a pull request now</Button>
            )}
            {c.mayEdit && (
              <Button size="compact-sm" fz="xs" variant="default" leftSection={<TbPencil size={13} />} disabled={busy}
                onClick={() => setText(editing ? null : body)}>{editing ? 'Cancel' : 'Edit'}</Button>
            )}
            {c.mayDismiss && (
              <Button size="compact-sm" fz="xs" variant="subtle" color="gray" leftSection={<TbX size={13} />} disabled={busy}
                onClick={() => onAct(c, 'dismiss')}>Dismiss</Button>
            )}
          </Group>
        </Group>
        <Text fw={700} size="md" mt={4} lh={1.3}>{c.summary}</Text>
        <Text size="xs" c="dimmed">For {scopeText(c)} · suggested {fmtAgo(c.createdAt, now)}</Text>
      </Box>
      <Steps c={c} now={now} />
      {c.problem && <Alert color="warning" variant="light" p={6}><Text size="xs">{c.problem}</Text></Alert>}
      <Box>
        <SectionLabel>Why</SectionLabel>
        <Text size="sm" lh={1.45}>{c.why ?? 'Antiphon gave no reason.'}</Text>
      </Box>
      <Box>
        <SectionLabel right={c.filePath ? <Text size="10px" lh={1.5} ff="monospace" c="dimmed" truncate>{c.filePath}</Text>
          : undefined}>The change</SectionLabel>
        {text === null ? (c.patchText ? <DiffHunk hunk={patchHunk(c)} />
          : <Text size="xs" c="dimmed">Antiphon wrote no change.</Text>) : (
          <>
            <Textarea autosize minRows={4} aria-label="The change" value={text} onChange={(e) => setText(e.currentTarget.value)}
              styles={{ input: { fontFamily: 'monospace', fontSize: 11 } }} />
            <Button size="compact-xs" mt={6} disabled={!text.trim()}
              onClick={() => { onAct(c, 'edit', head + text); setText(null) }}>Save the change</Button>
          </>
        )}
      </Box>
      <Box>
        <SectionLabel>Tried on old reviews</SectionLabel>
        {c.replay ? <Replay r={c.replay} />
          : <Text size="xs" c="dimmed">{['refused', 'failed', 'rejected', 'merged'].includes(c.status) ? 'No.' : 'Not yet.'}</Text>}
      </Box>
      <Box>
        <SectionLabel right={<Text size="xs" c="dimmed">{c.disputes.length}</Text>}>Disputes that led to it</SectionLabel>
        {c.disputes.length === 0 && <Text size="xs" c="dimmed">None: a person asked for it in a reply.</Text>}
        {c.disputes.map((d) => (
          <Box key={`${d.repo}-${d.prNumber}-${d.findingKey}-${d.login}`} py={5} style={{ borderTop: '1px solid var(--mantine-color-dark-5)' }}>
            <Group gap={6} wrap="nowrap">
              <PersonChip login={d.login} displayName={d.name} size="xs" />
              {d.prNumber && <PrRef repo={d.repo} number={d.prNumber} />}
              <Text size="xs" truncate flex={1} miw={0} title={d.title ?? undefined}>
                <Text span inherit ff="monospace" c="dimmed">{d.findingKey}</Text> {d.title}
              </Text>
              <Text size="10px" fw={600} c={d.won ? WON[d.won].color : 'warning.4'} style={{ whiteSpace: 'nowrap' }}>
                {d.won ? WON[d.won].says : 'not settled'}</Text>
              <Text size="10px" c="dimmed" style={{ whiteSpace: 'nowrap' }}>{fmtAgo(d.at, now)}</Text>
              <CodeHostThreadLink url={d.threadUrl} />
            </Group>
            {d.said && <Text size="xs" c="gray.4" fs="italic" pl={24}>“{d.said}”</Text>}
          </Box>
        ))}
      </Box>
    </Stack>
  )
}
