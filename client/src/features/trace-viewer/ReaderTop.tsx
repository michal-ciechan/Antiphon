import { Badge, Box, Button, Group, Stack, Text, Tooltip, UnstyledButton } from '@mantine/core'
import { useState } from 'react'
import { RenderedMarkdown } from '../../shared/RenderedMarkdown'
import { Glyph } from './ReaderGlyph'
import { RawButtons } from './RawButtons'
import { answerFile, promptFile } from './readerDownloads'
import type { Moment, ReaderDoc } from './readerModel'
import { describeText, reviewAnswer, type ReviewAnswer } from './readerText'
import classes from './reader.module.css'

const SEVERITY: Record<string, string> = { blocker: 'red', major: 'orange', minor: 'yellow', nit: 'gray' }
const passed = (result: string) => /^(pass|ok|clean)/i.test(result)

function Findings({ answer }: { answer: ReviewAnswer }) {
  const ok = answer.checks.filter((c) => passed(c.result))
  const other = answer.checks.filter((c) => !passed(c.result) && !/^finding/i.test(c.result))
  return (
    <Stack gap={4}>
      {answer.findings.length === 0 && <Text size="sm">Nothing found.</Text>}
      {answer.findings.map((f, i) => (
        <Group key={i} gap={8} wrap="nowrap" align="flex-start">
          <Badge size="xs" variant="light" color={SEVERITY[f.severity] ?? 'gray'} mt={3} style={{ flexShrink: 0 }}>{f.severity}</Badge>
          <Box miw={0}>
            <Text size="sm" fw={600} style={{ overflowWrap: 'anywhere' }}>{f.title}</Text>
            <Text size="xs" c="dimmed" style={{ overflowWrap: 'anywhere' }}>
              {[f.file && `${f.file}${f.line ? `:${f.line}` : ''}`, f.checkId ?? 'no check asked', f.confidence !== null
                && `${Math.round(f.confidence * 100)}% sure`].filter(Boolean).join(' · ')}
            </Text>
            {f.body && <Text size="xs" lineClamp={3} title={f.body}>{f.body}</Text>}
          </Box>
        </Group>
      ))}
      {answer.checks.length > 0 && (
        <Text size="xs" c="dimmed">
          {answer.checks.length} {answer.checks.length === 1 ? 'check' : 'checks'}:{' '}
          <Tooltip label={ok.map((c) => c.id).join(', ')} disabled={!ok.length}><span>{ok.length} passed</span></Tooltip>
          {answer.checks.length - ok.length - other.length > 0 && `, ${answer.checks.length - ok.length - other.length} with a finding`}
          {other.length > 0 && `, ${other.map((c) => `${c.id} ${c.result}`).join(', ')}`}
        </Text>
      )}
    </Stack>
  )
}

/** The result: findings as findings, other answers as text, a failure as its reason, and while it works, what it is doing now. */
export function ReaderAnswer({ doc, downloads, lines = 6 }: { doc: ReaderDoc; downloads: boolean; lines?: number }) {
  const [whole, setWhole] = useState(false)
  const findings = reviewAnswer(doc.answer)
  const file = answerFile(doc)
  const newest = doc.steps.at(-1)
  const said = doc.steps.filter((s) => s.kind === 'say' && s.output).at(-1)?.output
  const long = !!doc.answer && (doc.answer.length > lines * 110 || doc.answer.split('\n').length > lines)
  const title = doc.state === 'running' ? (doc.answer ? 'Last answer' : 'Still working') : doc.state === 'failed' ? 'Failed' : 'Result'
  return (
    <Stack gap={4} data-testid="reader-answer" miw={0}>
      <Group justify="space-between" wrap="nowrap" gap={4} mih={22}>
        <Text size="xs" fw={700} c={doc.state === 'failed' ? 'red.4' : 'dimmed'} tt="uppercase"
          style={{ letterSpacing: 0.8 }}>{title}</Text>
        {file && <RawButtons file={file} label="final output" download={downloads} />}
      </Group>
      {doc.state === 'failed' && doc.reason && <Text size="sm" fw={600}>{doc.reason[0].toUpperCase() + doc.reason.slice(1)}.</Text>}
      {doc.state === 'running' && !doc.answer && (
        <>
          <Text size="sm" fw={600}>{newest ? `${newest.running ? 'Now' : 'Latest step'}: ${describeText(newest.text)}`
            : 'Just started.'}</Text>
          {said && <Text size="xs" c="dimmed" lineClamp={3}>It last said: {said}</Text>}
        </>
      )}
      {findings ? <Findings answer={findings} /> : doc.answer && (
        <>
          <Box fz="sm" style={whole || !long ? { overflowWrap: 'anywhere' }
            : { maxHeight: `${lines * 1.55}em`, overflow: 'hidden', overflowWrap: 'anywhere',
              maskImage: 'linear-gradient(#000 70%, transparent)' }}
            className={classes.answer}>
            {/^\s*[[{@]/.test(doc.answer) ? <Text size="xs" ff="monospace" style={{ whiteSpace: 'pre-wrap' }}>{doc.answer}</Text>
              : <RenderedMarkdown>{doc.answer}</RenderedMarkdown>}
          </Box>
          {long && <Button size="compact-xs" variant="subtle" onClick={() => setWhole(!whole)}
            style={{ alignSelf: 'flex-start' }}>{whole ? 'Show less' : 'Show all of it'}</Button>}
        </>
      )}
      {doc.state === 'done' && !doc.answer && <Text size="sm" c="dimmed">It ended without an answer.</Text>}
    </Stack>
  )
}

/** The original prompt, one line until opened. */
export function ReaderPrompt({ doc, downloads }: { doc: ReaderDoc; downloads: boolean }) {
  const [open, setOpen] = useState(false)
  const file = promptFile(doc)
  if (!file) return null
  return (
    <Group gap={6} wrap="nowrap" align="flex-start" data-testid="reader-prompt">
      <Text size="xs" fw={700} c="dimmed" tt="uppercase" mt={2} style={{ letterSpacing: 0.8, flexShrink: 0 }}>Asked</Text>
      <UnstyledButton onClick={() => setOpen(!open)} aria-expanded={open} aria-label="Original prompt" style={{ minWidth: 0, flex: 1 }}>
        <Text size="xs" lineClamp={open ? undefined : 1} mt={2}
          style={{ whiteSpace: open ? 'pre-wrap' : undefined, overflowWrap: 'anywhere' }}>{file.text}</Text>
      </UnstyledButton>
      <RawButtons file={file} label="original prompt" download={downloads} />
    </Group>
  )
}

const TONE = { bad: 'red.4', warn: 'yellow.4', plain: undefined }

/** The moments that mattered. Each one opens its step. As `chips` they share a line. */
export function ReaderMoments({ moments, onPick, chips = false,
  most = 7 }: { moments: Moment[]; onPick: (stepId: string) => void; chips?: boolean; most?: number }) {
  const [all, setAll] = useState(false)
  // With too many, the ones that went wrong are kept.
  const ranked = [...moments].sort((a, b) => Number(b.tone !== 'plain') - Number(a.tone !== 'plain')).slice(0, most)
  const shown = all || moments.length <= most ? moments : moments.filter((m) => ranked.includes(m))
  const items = shown.map((m) => (
    <UnstyledButton key={m.id} onClick={() => onPick(m.stepId)} className={chips ? classes.chip : classes.row} style={{ minWidth: 0 }}>
      <Group gap={6} wrap="nowrap" px={chips ? 0 : 4} py={chips ? 0 : 2} miw={0}>
        <Glyph icon={m.icon} bad={m.tone === 'bad'} size={13} />
        <Text size="xs" c={TONE[m.tone]} className={classes.oneLine} title={m.text} maw={chips ? 260 : undefined}>{m.text}</Text>
      </Group>
    </UnstyledButton>
  ))
  const more = moments.length > most && (
    <Button size="compact-xs" variant="subtle" color="gray" onClick={() => setAll(!all)}
      style={{ alignSelf: 'flex-start' }}>{all ? 'Show fewer' : `${moments.length - shown.length} more`}</Button>
  )
  if (chips) return <Group gap={6} wrap="wrap" data-testid="reader-moments">{items}{more}</Group>
  return (
    <Stack gap={0} data-testid="reader-moments" miw={0}>
      <Text size="xs" fw={700} c="dimmed" tt="uppercase" mih={22} style={{ letterSpacing: 0.8, lineHeight: '22px' }}>What mattered</Text>
      {items.length ? items : <Text size="xs" c="dimmed">Nothing stood out.</Text>}
      {more}
    </Stack>
  )
}
