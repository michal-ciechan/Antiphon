import { Box, Code, Group, Stack, Text, UnstyledButton } from '@mantine/core'
import { useState, type ReactNode } from 'react'
import { TbChevronRight } from 'react-icons/tb'
import { RawButtons } from './RawButtons'
import { stepFile, type StepPart } from './readerDownloads'
import type { ReaderDoc, ReaderStep } from './readerModel'
import { describeText } from './readerText'
import { tokensText, tokensTitle } from './readerWords'
import { formatDuration, prettyJson } from './traceFormat'
import { StepGlyph } from './ReaderGlyph'
import classes from './reader.module.css'

function Fold({ label, open: initial = false, right,
  children }: { label: ReactNode; open?: boolean; right?: ReactNode; children: ReactNode }) {
  const [open, setOpen] = useState(initial)
  return (
    <Box>
      <Group gap={4} wrap="nowrap" justify="space-between">
        <UnstyledButton onClick={() => setOpen(!open)} aria-expanded={open} style={{ minWidth: 0 }}>
          <Group gap={4} wrap="nowrap">
            <TbChevronRight size={12} style={{ flexShrink: 0, transform: open ? 'rotate(90deg)' : undefined }} />
            {typeof label === 'string' ? <Text size="xs" fw={600}>{label}</Text> : label}
          </Group>
        </UnstyledButton>
        {right}
      </Group>
      {open && children}
    </Box>
  )
}

function DiffText({ text }: { text: string }) {
  const color = (line: string) => (/^(\+\+\+|---)/.test(line) ? 'dimmed' : line.startsWith('+') ? 'green.4' : line.startsWith('-') ? 'red.4'
    : line.startsWith('@@') ? 'blue.4' : undefined)
  return <>{text.split('\n').map((line, i) => <Text key={i} component="span" display="block" fz="inherit" ff="inherit"
    c={color(line)}>{line || ' '}</Text>)}</>
}

function Part({ doc, step, part, title, downloads, fold }: {
  doc: ReaderDoc; step: ReaderStep; part: Exclude<StepPart, 'all'>; title: string; downloads: boolean; fold?: boolean
}) {
  const file = stepFile(doc, step, part)
  if (!file) return null
  // A command, a path or a prompt reads better alone than inside its JSON; the buttons still give the raw text.
  const command = part === 'input' && step.text.full && (step.text.icon === 'test' || step.text.icon === 'run') ? step.text.full : null
  const body = (
    <Code block className={classes.code} mah={360} style={{ overflow: 'auto' }} mt={2}>
      {part === 'diff' ? <DiffText text={file.text} /> : command ?? prettyJson(file.text)}
    </Code>
  )
  const buttons = <RawButtons file={file} label={part === 'input' || part === 'output' ? `raw ${part}` : part} download={downloads} />
  if (fold) return <Fold label={title} right={buttons}>{body}</Fold>
  return (
    <Box>
      <Group gap={4} justify="space-between" wrap="nowrap"><Text size="xs" fw={600}>{title}</Text>{buttons}</Group>
      {body}
    </Box>
  )
}

/** One step: what went in and what came out, as it was sent. Thinking and the server's own data stay folded. */
export function ReaderStepDetails({ doc, step, downloads,
  header = true }: { doc: ReaderDoc; step: ReaderStep; downloads: boolean; header?: boolean }) {
  const messages = step.kind === 'queued' || step.kind === 'turn' || step.kind === 'attempt'
  const facts = [
    step.durationMs !== null ? formatDuration(step.durationMs) : null, step.tokens ? tokensText(step.tokens) : null, step.cost?.text,
      step.model,
  ].filter(Boolean)
  const nothing = !step.input && !step.output && !step.extra.length && !step.diff && !step.thinking
  return (
    <Stack gap={8} data-testid="step-details" miw={0}>
      {header && (
        <Stack gap={2}>
          <Group gap={6} wrap="nowrap" align="flex-start">
            <Box mt={3} lh={1}><StepGlyph step={step} /></Box>
            <Text size="sm" fw={600} lineClamp={3} style={{ overflowWrap: 'anywhere' }}>{describeText(step.text)}</Text>
          </Group>
          {facts.length > 0 && <Text size="xs" c="dimmed"
            title={step.tokens ? tokensTitle(step.tokens) : undefined}>{facts.join(' · ')}</Text>}
        </Stack>
      )}
      {step.shortened && <Text size="xs" c="yellow.4">{step.shortened}.</Text>}
      {step.gaps.map((gap) => <Text key={gap} size="xs" c="yellow.4">{gap}</Text>)}
      <Part doc={doc} step={step} part="thinking" title="Thinking" downloads={downloads} fold />
      <Part doc={doc} step={step} part="input" title={messages ? 'Prompt' : 'Input'} downloads={downloads} />
      <Part doc={doc} step={step} part="output" title={step.kind === 'say' ? 'Said' : 'Output'} downloads={downloads} />
      <Part doc={doc} step={step} part="diff" title="Diff" downloads={downloads} />
      {step.extra.map((e) => (
        <Box key={e.name}>
          <Text size="xs" fw={600}>{e.name}</Text>
          <Code block className={classes.code} mt={2}>{e.text}</Code>
        </Box>
      ))}
      {nothing && <Text size="xs" c="dimmed">{step.running ? 'Still running: there is nothing to show yet.'
        : 'The server sent no text for this step.'}</Text>}
      {step.kind === 'say' && !step.input && <Text size="xs" fz={11}
        c="dimmed">What was sent to the model for this one step is not kept here.</Text>}
      <Fold label={<Text size="xs" c="dimmed">All recorded data</Text>}>
        <Code block className={classes.code} mah={300} style={{ overflow: 'auto' }} mt={2}>{JSON.stringify(step.raw, null, 2)}</Code>
      </Fold>
    </Stack>
  )
}
