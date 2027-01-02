import { Badge, Box, Button, Group, Loader, Stack, Text, Tooltip, UnstyledButton } from '@mantine/core'
import { useState } from 'react'
import { TbChevronRight, TbHourglass } from 'react-icons/tb'
import { StepMenu } from './RawButtons'
import { ReaderStepDetails } from './ReaderStepDetails'
import { STATE, tokensText, tokensTitle } from './readerWords'
import { StepGlyph } from './ReaderGlyph'
import type { ReaderDoc, ReaderGroup, ReaderStep } from './readerModel'
import { describeText, firstLine } from './readerText'
import { formatDuration } from './traceFormat'
import classes from './reader.module.css'

/** Rows drawn before "Show the rest": a long session has thousands. */
const FIRST = 250

export interface StepsView {
  doc: ReaderDoc
  /** Wall-clock times (a session) or time since the start (a reviewer). */
  clock: boolean
  /** Details open under the row instead of beside the list. */
  inline: boolean
  selectedId: string | null
  onSelect: (id: string | null) => void
  search: string
  failuresOnly: boolean
  openThinking: boolean
}

const pad = (n: number) => String(n).padStart(2, '0')
function timeText(ms: number | null, view: Pick<StepsView, 'doc' | 'clock'>): string {
  if (ms === null) return ''
  if (view.clock) return new Date(ms).toLocaleTimeString([], { hour: '2-digit', minute: '2-digit', hour12: false })
  const s = Math.max(0, Math.round((ms - (view.doc.startMs ?? ms)) / 1000))
  return s >= 3600 ? `${Math.floor(s / 3600)}:${pad(Math.floor(s / 60) % 60)}:${pad(s % 60)}` : `${Math.floor(s / 60)}:${pad(s % 60)}`
}

function matches(step: ReaderStep, needle: string): boolean {
  return [describeText(step.text), step.text.full, step.toolName, step.input, step.output,
    step.thinking].some((t) => t?.toLowerCase().includes(needle))
}

function Thinking({ text, chars, open: forced }: { text: string | null; chars: number; open: boolean }) {
  const [own, setOwn] = useState<boolean | null>(null)
  const open = own ?? forced
  if (!text && !chars) return null
  if (!text) return <Text size="xs" c="dimmed"
    fs="italic">Thought for {chars.toLocaleString('en-US')} characters; the text was not sent</Text>
  return (
    <UnstyledButton onClick={() => setOwn(!open)} aria-expanded={open} aria-label="Thinking" display="block" w="100%"
      style={{ minWidth: 0 }}>
      <Group gap={4} wrap="nowrap" align="flex-start" c="dimmed">
        <TbChevronRight size={12} style={{ marginTop: 3, flexShrink: 0, transform: open ? 'rotate(90deg)' : undefined }} />
        <Text size="xs" fs="italic" className={open ? undefined : classes.oneLine}
          style={open ? { whiteSpace: 'pre-wrap', overflowWrap: 'anywhere' } : { minWidth: 0 }}>
          {open ? text : `Thinking: ${firstLine(text)}`}
        </Text>
      </Group>
    </UnstyledButton>
  )
}

function Row({ step, view }: { step: ReaderStep; view: StepsView }) {
  const selected = view.selectedId === step.id
  const label = describeText(step.text)
  const said = step.kind === 'say' && step.text.icon === 'say' && !!step.output
  const plain = step.kind === 'note'
  return (
    <Box>
      <Box className={classes.row} data-selected={selected || undefined} data-step={step.id} pl={step.depth * 16}>
        <Box className={classes.main}>
          <Text size="xs" fz={11} c="dimmed" className={classes.time}>{timeText(step.startMs, view)}</Text>
          {step.running ? <Loader size={14} color="yellow" className={classes.icon} /> : <StepGlyph step={step} />}
          <Box className={classes.words}>
            {step.kind !== 'thinking' && (
              <UnstyledButton display="block" w="100%" onClick={() => view.onSelect(selected && view.inline ? null : step.id)}
                aria-label={label}
                aria-expanded={view.inline ? selected : undefined} aria-current={!view.inline && selected ? true : undefined}>
                <Text size={said ? 'sm' : 'xs'} className={said ? undefined : classes.action} c={plain ? 'dimmed' : undefined}
                  lineClamp={said ? 3 : 1} title={said ? undefined : step.text.full ?? undefined}
                  style={{ overflowWrap: 'anywhere', ...(said ? { whiteSpace: 'pre-line' } : { wordBreak: 'break-all' }) }}>
                  {said ? step.output : (
                    <>
                      {step.text.verb && <Text span inherit fw={600}>{step.text.verb}{step.text.target || step.text.note ? ' ' : ''}</Text>}
                      {step.text.target && <Text span inherit c={step.kind === 'queued' ? undefined : 'dimmed'}>{step.text.target}</Text>}
                      {step.text.note && <Text span inherit c={step.text.bad ? 'red.4' : 'dimmed'}
                        fw={step.text.bad ? 600 : undefined}>{step.text.target ? ' · ' : ''}{step.text.note}</Text>}
                    </>
                  )}
                </Text>
              </UnstyledButton>
            )}
            <Thinking text={step.thinking} chars={step.thinkingChars} open={view.openThinking} />
          </Box>
          <Text size="xs" fz={11} c="dimmed" className={classes.numbers} component="div">
            {step.shortened && step.kind !== 'note' && <Tooltip label={step.shortened}><Text span inherit
              c="yellow.4">shortened</Text></Tooltip>}
            {step.gaps.length > 0 && <Tooltip label={step.gaps.join(' ')}><Text span inherit c="yellow.4">cut</Text></Tooltip>}
            {!view.inline && step.tokens && <span title={tokensTitle(step.tokens)}>{tokensText(step.tokens)}</span>}
            {!view.inline && step.cost && <span title={step.cost.title}>{step.cost.text}</span>}
            {step.durationMs !== null && <span>{formatDuration(step.durationMs)}</span>}
          </Text>
        </Box>
        <StepMenu doc={view.doc} step={step} label={label} />
      </Box>
      {selected && view.inline && (
        <Box pl={16} pr={4} py={6} ml={8} style={{ borderLeft: '1px solid var(--mantine-color-default-border)' }}>
          <ReaderStepDetails doc={view.doc} step={step} header={false} />
        </Box>
      )}
    </Box>
  )
}

function GroupHead({ group, view, now }: { group: ReaderGroup; view: StepsView; now: number }) {
  const { head } = group
  const selected = view.selectedId === head.id
  const turn = head.kind === 'turn'
  const state = STATE[group.state]
  const elapsed = head.durationMs ?? (group.state === 'running' && head.startMs !== null && now > head.startMs ? now - head.startMs : null)
  return (
    <Box>
      {(group.waitedMs ?? 0) >= 1000 && (
        <Group gap={4} c="dimmed" pl={6}><TbHourglass size={11} /><Text size="xs"
          fz={11}>waited {formatDuration(group.waitedMs ?? 0)} for this message</Text></Group>
      )}
      <Box className={classes.row} data-selected={selected || undefined} data-step={head.id}>
        <Box className={classes.main} style={{ flexWrap: 'wrap', rowGap: 0 }}>
          <Text size="xs" fz={11} c="dimmed" className={classes.time}>{timeText(head.startMs, view)}</Text>
          <StepGlyph step={head} />
          <UnstyledButton className={classes.words} style={{ flexBasis: 160 }}
            onClick={() => view.onSelect(selected && view.inline ? null : head.id)} aria-label={describeText(head.text)}
            aria-expanded={view.inline ? selected : undefined}>
            <Text size="sm" fw={600} style={{ whiteSpace: turn ? 'pre-line' : undefined, overflowWrap: 'anywhere' }} lineClamp={4}>
              {turn ? head.input ?? head.text.target : group.title}
            </Text>
            {turn && group.title && <Text size="xs" fz={11} c="dimmed" tt="uppercase" style={{ letterSpacing: 0.6 }}>{group.title}</Text>}
          </UnstyledButton>
          <Group gap={8} wrap="wrap" style={{ rowGap: 0 }} ml={view.inline ? 68 : 0}>
            {group.state !== 'done' && <Badge size="xs" variant="light" color={state.color}>{state.label}</Badge>}
            {group.reason && <Text size="xs" c="red.4">{group.reason}</Text>}
            <Text size="xs" fz={11} c="dimmed" className={classes.numbers} component="div">
              {!!group.modelCalls && !view.inline && <span title="Calls to the model">{group.modelCalls}×</span>}
              {head.tokens && <span title={tokensTitle(head.tokens)}>{tokensText(head.tokens)}</span>}
              {elapsed !== null && <span title={head.durationMs === null ? 'So far'
                : undefined}>{formatDuration(elapsed)}{head.durationMs === null ? ' so far' : ''}</span>}
            </Text>
          </Group>
        </Box>
        <StepMenu doc={view.doc} step={head} label={describeText(head.text)} />
      </Box>
      {selected && view.inline && <Box pl={24} py={6}><ReaderStepDetails doc={view.doc} step={head}
        header={false} /></Box>}
    </Box>
  )
}

/** The lines of a session before those on the page. */
export interface OlderSteps {
  /** The server has lines that are not loaded. */
  more: boolean
  loading: boolean
  failed: boolean
  load: () => void
  /** Makes a change that adds rows at the top, without moving what is being read. */
  keepPlace: (change: () => void) => void
}

/** Every step in order, under its attempt or turn. `tail` keeps the newest rows of a long session, otherwise the first. */
export function ReaderSteps({ view, now, tail = false, older }: { view: StepsView; now: number; tail?: boolean; older?: OlderSteps }) {
  const [all, setAll] = useState(false)
  const needle = view.search.trim().toLowerCase()
  const narrowed = !!needle || view.failuresOnly
  const groups = view.doc.groups.map((group) => ({
    group, steps: group.steps.filter((s) => (!needle || matches(s, needle)) && (!view.failuresOnly || s.failed || s.text.bad)),
  })).filter(({ group, steps }) => !narrowed || steps.length > 0 || (view.failuresOnly && !needle && group.state === 'failed')
    || (!!needle && !view.failuresOnly && matches(group.head, needle)))
  const flat = groups.flatMap((g) => g.steps)
  const at = flat.findIndex((s) => s.id === view.selectedId)
  const whole = all || flat.length <= FIRST || (at >= 0 && (tail ? at < flat.length - FIRST : at >= FIRST))
  const shown = whole ? null : new Set(tail ? flat.slice(-FIRST) : flat.slice(0, FIRST))
  const draw = () => setAll(true)
  // One button for both: rows that are loaded but not drawn come first, then lines from the server.
  const rest = older ? (!whole || older.more) && (
    <Button size="compact-xs" variant="subtle" color={older.failed ? 'red' : undefined} loading={older.loading}
      onClick={() => { if (whole) { draw(); older.load() } else older.keepPlace(draw) }}>
      {older.failed ? 'Could not load, try again' : 'Show older'}</Button>
  ) : !whole && <Button size="compact-xs" variant="subtle"
    onClick={draw}>Show {(flat.length - FIRST).toLocaleString('en-US')} {tail ? 'earlier' : 'more'} steps</Button>
  if (!groups.length) {
    const among = older?.more ? ' in the lines loaded so far' : ''
    return (
      <>
        <Text size="xs" c="dimmed" p="sm">{view.failuresOnly && !needle ? `Nothing failed${among}.` : `No step matches${among}.`}</Text>
        {older?.more && rest}
      </>
    )
  }
  return (
    <Stack gap={0} data-testid="reader-steps">
      {tail && rest}
      {groups.map(({ group, steps }) => {
        const rows = shown ? steps.filter((s) => shown.has(s)) : steps
        if (shown && !rows.length && steps.length) return null
        return (
          <Box key={group.id} className={classes.group}>
            {(view.doc.groups.length > 1 || group.head.kind === 'turn') && <GroupHead group={group} view={view} now={now} />}
            {rows.map((step) => <Row key={step.id} step={step} view={view} />)}
          </Box>
        )
      })}
      {!tail && rest}
    </Stack>
  )
}
