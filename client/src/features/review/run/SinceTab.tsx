import { Anchor, Box, Button, Group, Paper, Stack, Text, ThemeIcon, Tooltip, UnstyledButton } from '@mantine/core'
import { useMediaQuery } from '@mantine/hooks'
import { useMemo, useState, type ReactNode } from 'react'
import {
  TbAlertTriangle, TbChevronDown, TbChevronRight, TbGavel, TbGitCommit, TbGitMerge, TbGitPullRequest, TbMessage2, TbPlayerPause,
    TbPresentation,
  TbSearch, TbUserQuestion,
} from 'react-icons/tb'
import { Link } from 'react-router'
import type { ReviewFindingDto, ReviewRunDetailDto } from '../../../api/reviewEngine'
import { UserAvatar } from '../../../shared/people/UserAvatar'
import { useSuggestion } from '../../../shared/suggestions'
import { SectionLabel } from '../components/SectionLabel'
import { fmtAgo } from '../reviewFormat'
import { FINDING_STATUS_META, SEVERITY_META } from '../reviewMeta'
import { extrasOf } from './runExtras'
import { newsOf, roundAt, stillOpen, type News, type NewsKind } from './sinceModel'

const ICON: Record<NewsKind, { icon: ReactNode; color: string }> = {
  opened: { icon: <TbGitPullRequest size={13} />, color: 'gray' },
  push: { icon: <TbGitCommit size={13} />, color: 'gray' },
  round: { icon: <TbSearch size={13} />, color: 'active' },
  answer: { icon: <TbMessage2 size={13} />, color: 'warning' },
  handover: { icon: <TbUserQuestion size={13} />, color: 'pink' },
  decision: { icon: <TbGavel size={13} />, color: 'pink' },
  failed: { icon: <TbAlertTriangle size={13} />, color: 'danger' },
  paused: { icon: <TbPlayerPause size={13} />, color: 'yellow' },
  merged: { icon: <TbGitMerge size={13} />, color: 'violet' },
}

const runPath = (runId: string, query: string) => `/reviews/${encodeURIComponent(runId)}?${query}`

/** Titles carry `code` in backticks. */
function Title({ text }: { text: string }) {
  return <>{text.split('`').map((part, i) => (i % 2 ? <Text key={i} span inherit ff="monospace">{part}</Text> : part))}</>
}

function FindingLink({ runId, f }: { runId: string; f: ReviewFindingDto }) {
  return (
    <Tooltip label={`${SEVERITY_META[f.severity].label}: ${f.title}`} multiline maw={340} openDelay={150}>
      <Anchor component={Link} to={runPath(runId, `tab=findings&finding=${encodeURIComponent(f.key)}`)} size="sm" ff="monospace">
        {f.key}</Anchor>
    </Tooltip>
  )
}

function NewsRow({ n, runId, now, seen, mine }: { n: News; runId: string; now: number; seen: boolean; mine: boolean }) {
  const { icon, color } = ICON[n.kind]
  const only = n.findings.length === 1 ? n.findings[0] : null
  return (
    <Group gap={8} wrap="nowrap" align="flex-start" py={5}
      style={{ borderTop: '1px solid var(--mantine-color-dark-5)', opacity: seen ? 0.7 : 1 }} data-testid="since-row">
      <Tooltip label={new Date(n.at).toLocaleString()}>
        <Text size="xs" c="dimmed" w={62} pt={2} style={{ flexShrink: 0, whiteSpace: 'nowrap' }}>{fmtAgo(n.at, now)}</Text>
      </Tooltip>
      <ThemeIcon size={20} radius="xl" variant="light" color={color} style={{ flexShrink: 0 }}>{icon}</ThemeIcon>
      <Box style={{ minWidth: 0, flex: 1 }}>
        <Text size="sm" lh={1.45} component="div">
          {n.login && mine && 'You '}
          {n.login && !mine && <><UserAvatar login={n.login} displayName={n.name} size="xs" withName />{' '}</>}
          {n.kind === 'answer' && !n.login && 'Antiphon '}
          {n.kind === 'round' && n.findings.length === 0
            ? <Anchor component={Link} to={runPath(runId, 'tab=timeline')} size="sm" c="inherit">{n.text}</Anchor>
            : mine ? n.text.replace(/^was /, 'were ').replace(/^says /, 'said ').replace(/^disagrees /, 'disagreed ') : n.text}{' '}
          {n.findings.map((f, i) => <span key={f.id}>{i > 0 && ', '}<FindingLink runId={runId} f={f} /></span>)}
          {only && <Text span size="sm" c="dimmed"> <Title text={only.title} /></Text>}
        </Text>
        {n.quote && <Text size="xs" c="dimmed" lineClamp={2}>“{n.quote}”</Text>}
      </Box>
    </Group>
  )
}

/** Folds on a phone, always open where there is room. */
function Block({ title, narrow, startOpen, children }: { title: ReactNode; narrow: boolean; startOpen: boolean; children: ReactNode }) {
  const [open, setOpen] = useState(startOpen)
  return (
    <Paper withBorder radius="md" p="sm">
      {narrow ? (
        <UnstyledButton w="100%" onClick={() => setOpen((v) => !v)} aria-expanded={open}>
          <Group gap={6} wrap="nowrap">{open ? <TbChevronDown size={14} /> : <TbChevronRight size={14} />}{title}</Group>
        </UnstyledButton>
      ) : title}
      {(open || !narrow) && <Box mt={6}>{children}</Box>}
    </Paper>
  )
}

function About({ run, narrow }: { run: ReviewRunDetailDto; narrow: boolean }) {
  // The server does not write these lines yet. A line nobody can check is not shown.
  const unbuilt = useSuggestion('waits-for-server')
  const lines = (unbuilt ? (extrasOf(run).about ?? []) : []).filter((l) => l.source.url)
  if (lines.length === 0) return null
  return (
    <Block narrow={narrow} startOpen
      title={<Tooltip label="Written by a model. Each line links to what it was read from.">
        <Box><SectionLabel>What it does</SectionLabel></Box></Tooltip>}>
      <Stack gap={6}>
        {lines.map((l) => (
          <Text key={l.text} size="sm" lh={1.45}>
            {l.text}{' '}
            <Anchor href={l.source.url} target="_blank" rel="noopener noreferrer" size="xs" ff="monospace"
              style={{ overflowWrap: 'anywhere' }}>{l.source.label}</Anchor>
          </Text>
        ))}
        <Group gap={12}>
          <Anchor component={Link} to={runPath(run.id, 'tab=deck')}
            size="xs"><TbPresentation size={12} style={{ verticalAlign: -2 }} /> See it as slides</Anchor>
          <Text size="xs" c="dimmed">Written by a model</Text>
        </Group>
      </Stack>
    </Block>
  )
}

const SHOWN = 6

function StillOpen({ run, findings, narrow }: { run: ReviewRunDetailDto; findings: ReviewFindingDto[]; narrow: boolean }) {
  const open = stillOpen(findings)
  return (
    <Block narrow={narrow} startOpen={!narrow}
      title={<SectionLabel>{open.length === 0 ? 'Nothing open' : `Still open, ${open.length}`}</SectionLabel>}>
      {open.length === 0 &&
        <Text size="sm" c="dimmed">{findings.length ? 'Every finding has been dealt with.' : 'No findings so far.'}</Text>}
      <Stack gap={0}>
        {open.slice(0, SHOWN).map((f) => (
          <Anchor key={f.id} component={Link} to={runPath(run.id, `tab=findings&finding=${encodeURIComponent(f.key)}`)} underline="never"
            c="inherit" py={4}
            style={{ borderTop: '1px solid var(--mantine-color-dark-5)' }}>
            <Group gap={8} wrap="nowrap" align="flex-start">
              <Text size="xs" fw={700} c={`${SEVERITY_META[f.severity].color}.4`} w={46} pt={1} style={{ flexShrink: 0 }}>
                {SEVERITY_META[f.severity].label}</Text>
              <Box style={{ minWidth: 0 }}>
                <Text size="sm" lh={1.35} lineClamp={2}><Title text={f.title} /></Text>
                <Text size="xs" c="dimmed" ff="monospace" truncate>
                  {f.key} · {f.filePath.split('/').at(-1)}{f.lineStart ? `:${f.lineStart}` : ''}{f.status !== 'Open' &&
                    ` · ${FINDING_STATUS_META[f.status].label}`}
                </Text>
              </Box>
            </Group>
          </Anchor>
        ))}
      </Stack>
      {open.length > SHOWN && <Anchor component={Link} to={runPath(run.id, 'tab=findings')} size="xs">All {open.length}</Anchor>}
    </Block>
  )
}

/** How many already seen things stay in view, so the new ones have something to follow on from. */
const CONTEXT = 3

/** What happened since the viewer last had this review open, or the whole story the first time. */
export function SinceTab({ run, findings, now, viewerLogin, last }: {
  run: ReviewRunDetailDto
  findings: ReviewFindingDto[]
  now: number
  viewerLogin: string | null
  /** When the viewer last had this review open; null the first time, undefined when that is not known. */
  last: string | null | undefined
}) {
  const narrow = useMediaQuery('(max-width: 900px)', false)
  const [all, setAll] = useState(false)
  const news = useMemo(() => newsOf(run, findings), [run, findings])
  // What the viewer did is no news to them, but being asked for something is.
  const mine = (n: News) => !!viewerLogin && n.login?.toLowerCase() === viewerLogin.toLowerCase()
  const fresh = last ? news.filter((n) => Date.parse(n.at) > Date.parse(last)) : news
  const older = last ? news.filter((n) => Date.parse(n.at) <= Date.parse(last)) : []
  const unseen = fresh.length
  const round = last ? roundAt(run, last) : null
  return (
    <Box data-testid="since-tab"
      style={{ display: 'grid', gridTemplateColumns: narrow ? 'minmax(0, 1fr)' : 'minmax(0, 1fr) minmax(320px, 440px)', gap: 12,
        alignItems: 'start' }}>
      {narrow && <About run={run} narrow />}
      <Paper withBorder radius="md" p="sm">
        <Group justify="space-between" gap="xs" wrap="wrap" mb={6}>
          <Group gap={8} wrap="wrap" align="baseline">
            <Text fw={700} size="md">
              {!last ? 'The story so far' : unseen === 0 ? 'Nothing new since you were here' : `${unseen} new since you were here`}
            </Text>
            <Text size="xs" c="dimmed">
              {last ? `You last opened it ${fmtAgo(last, now)}${round ? `, during round ${round}` : ''}.` : last === null
                ? 'Your first time here.' : ''}
            </Text>
          </Group>
          {older.length > CONTEXT && (
            <Button size="compact-xs" variant="subtle" color="gray" onClick={() => setAll((v) => !v)} aria-expanded={all}>
              {all ? 'Hide what you saw' : `Show all ${older.length} before that`}
            </Button>
          )}
        </Group>
        {fresh.map((n) => <NewsRow key={n.id} n={n} runId={run.id} now={now} seen={false} mine={mine(n)} />)}
        {(all || !narrow || fresh.length === 0) && older.length > 0 && (
          <>
            <Text size="10px" tt="uppercase" fw={700} c="dimmed" ta="center" py={4}
              style={{ borderTop: '1px solid var(--mantine-color-dark-3)' }}>
              You were here {fmtAgo(last!, now)}
            </Text>
            {(all ? older : older.slice(0, CONTEXT)).map((n) => <NewsRow key={n.id} n={n} runId={run.id} now={now} seen mine={mine(n)} />)}
          </>
        )}
      </Paper>
      <Stack gap="sm">
        {!narrow && <About run={run} narrow={false} />}
        <StillOpen run={run} findings={findings} narrow={narrow} />
      </Stack>
    </Box>
  )
}
