import { formatTokens, spanCostLabel, spanDurationMs } from './traceFormat'
import { buildTranscriptTrace, type OpenTelemetryDocument, type TranscriptSpan, type TranscriptTrace } from './traceModel'
import { describeText, describeTool, firstLine, helperText, reviewAnswer, type StepIcon, type StepText } from './readerText'

/** One transcript as the reader shows it, from a trace (a reviewer) or from stored session lines (an agent, a task). */
export interface ReaderDoc {
  /** Used in file names: "payments-api-612-concurrency-round-2". */
  /** The server masks keys and passwords in a reviewer's trace, but sends a session's text as it is. */
  masked: boolean
  name: string
  state: ReaderState
  /** Why it failed or stopped. */
  reason: string | null
  prompt: string | null
  answer: string | null
  promptCut: boolean
  answerCut: boolean
  groups: ReaderGroup[]
  /** Every step in order, the group rows left out. */
  steps: ReaderStep[]
  startMs: number | null
  totals: { model: string | null; tokens: ReaderTokens | null; costUsd: number | null; durationMs: number | null; exitCode: number | null }
  /** What is missing from this transcript, one sentence each. */
  gaps: string[]
  /** The data as the server sent it. */
  source: unknown
}

export type ReaderState = 'done' | 'failed' | 'running' | 'stopped'

export interface ReaderTokens { input: number; output: number; cacheRead: number; cacheWrite: number }

export interface ReaderStep {
  id: string
  kind: 'say' | 'thinking' | 'tool' | 'helper' | 'queued' | 'note' | 'attempt' | 'turn'
  text: StepText
  depth: number
  startMs: number | null
  durationMs: number | null
  failed: boolean
  running: boolean
  tokens: ReaderTokens | null
  cost: { text: string; title: string } | null
  model: string | null
  toolName: string | null
  input: string | null
  output: string | null
  thinking: string | null
  thinkingChars: number
  diff: string | null
  extra: { name: string; text: string }[]
  /** Said when the context was shortened during this step. */
  shortened: string | null
  gaps: string[]
  raw: unknown
}

/** An attempt of a reviewer, or a turn of a session. */
export interface ReaderGroup {
  id: string
  title: string
  state: ReaderState
  reason: string | null
  /** The group itself as a step: what went in, what came out. */
  head: ReaderStep
  steps: ReaderStep[]
  /** Time the session waited before this turn. */
  waitedMs?: number | null
  modelCalls?: number
}

export const sumTokens = (parts: (ReaderTokens | null)[]): ReaderTokens | null =>
  parts.some(Boolean)
    ? parts.reduce<ReaderTokens>((sum, t) => ({
        input: sum.input + (t?.input ?? 0), output: sum.output + (t?.output ?? 0),
        cacheRead: sum.cacheRead + (t?.cacheRead ?? 0), cacheWrite: sum.cacheWrite + (t?.cacheWrite ?? 0),
      }), { input: 0, output: 0, cacheRead: 0, cacheWrite: 0 })
    : null

const plural = (n: number, one: string, many = `${one}s`) => `${n.toLocaleString('en-US')} ${n === 1 ? one : many}`

/** What the model said: a reviewer's answer as "Answered: 1 finding", other text as its first line. */
export function describeSaid(said: string): StepText {
  const answer = reviewAnswer(said)
  if (answer) return { icon: 'answer', verb: 'Answered', target: '', note: answer.findings.length
    ? plural(answer.findings.length, 'finding') : 'nothing found' }
  if (/^\s*(\{[\s\S]*"findings"|@abf)/.test(said)) return { icon: 'answer', verb: 'Answered', target: '',
    note: 'cannot be read as findings', bad: true }
  return { icon: 'say', verb: '', target: firstLine(said), full: said }
}

/** Why a span failed, in the server's words. */
function reasonOf(span: TranscriptSpan): string | null {
  const { attributes, exitCode, statusMessage, errorType } = span.metadata
  const reason = attributes['antiphon.error.reason']
  const said = typeof reason === 'string' && reason ? reason : statusMessage
    || (errorType && errorType !== 'tool_error' ? errorType.replaceAll('_', ' ') : null)
  return said ?? (exitCode ? `exit code ${exitCode}` : null)
}

/** A span's tree or list label. Without its content a tool reads "Read a file". */
export function describeSpan(span: TranscriptSpan): StepText {
  const meta = span.metadata
  const input = span.input || null
  const output = span.output || null
  if (meta.attempt !== null && meta.kind === 'agent') return { icon: 'attempt', verb: `Attempt ${meta.attempt}`, target: '' }
  if (meta.kind === 'tool') return describeTool(meta.toolName, input, output, meta.isError ? 'failed' : meta.inProgress ? 'running'
    : 'done')
  if (meta.kind === 'agent') {
    const name = meta.name.replace(/^(invoke|create)_agent\s*/, '')
    return meta.subagent
      ? { ...helperText(input ? firstLine(input) : name, meta.isError), full: input ? `${name}: ${input}` : undefined }
      : { icon: 'attempt', verb: name, target: '' }
  }
  if (meta.kind === 'chat') {
    if (output) return describeSaid(output)
    const asked = meta.attributes['antiphon.tool_calls']
    if (meta.thinkingText || meta.thinkingChars) return { icon: 'think', verb: 'Thought', target: '' }
    return { icon: 'say', verb: 'Chose what to do next', target: '',
      ...(Array.isArray(asked) && asked.length ? { note: asked.join(', ') } : {}) }
  }
  return { icon: 'tool', verb: meta.name, target: '' }
}

export const spanName = (span: TranscriptSpan) => describeText(describeSpan(span))

function spanStep(span: TranscriptSpan, depth: number): ReaderStep {
  const meta = span.metadata
  const has = [meta.inputTokens, meta.outputTokens, meta.cacheReadTokens, meta.cacheCreationTokens].some((n) => n !== null)
  const extra = [['Error output', 'antiphon.stderr'], ['Error', 'antiphon.error'],
    ['HTTP body', 'antiphon.http.body']].flatMap(([name, key]) => {
    const value = meta.attributes[key]
    return typeof value === 'string' && value ? [{ name, text: value }] : []
  })
  const compaction = meta.compactions.find((e) => e.name === 'antiphon.compaction')
  const before = compaction?.attributes['antiphon.compaction.tokens_before']
  const after = compaction?.attributes['antiphon.compaction.tokens_after']
  return {
    id: span.id,
    kind: meta.kind === 'tool' ? 'tool' : meta.kind === 'agent' ? 'helper' : meta.kind === 'chat'
      ? (!span.output && meta.thinkingText ? 'thinking' : 'say') : 'note',
    text: describeSpan(span), depth, startMs: +span.startTime, durationMs: spanDurationMs(span), failed: meta.isError,
      running: meta.inProgress,
    tokens: has ? { input: meta.inputTokens ?? 0, output: meta.outputTokens ?? 0, cacheRead: meta.cacheReadTokens ?? 0,
      cacheWrite: meta.cacheCreationTokens ?? 0 } : null,
    cost: spanCostLabel(meta), model: meta.model, toolName: meta.toolName, input: span.input || null, output: span.output || null,
    thinking: meta.thinkingText, thinkingChars: meta.thinkingChars ?? meta.thinkingText?.length ?? 0, diff: meta.diff, extra,
    shortened: compaction
      ? `Context shortened${typeof before === 'number' ? ` at ${formatTokens(before)}${typeof after === 'number'
        ? ` to ${formatTokens(after)}` : ''} tokens` : ''}`
      : null,
    gaps: [
      ...(meta.contentTruncated ? ['Part of this text was cut out by the server. The place is marked in the text.'] : []),
      ...(meta.contentOmitted ? ['The server left this step’s text out: the transcript is too large.'] : []),
      ...(meta.resultUnrecorded ? ['No result was recorded for this call.'] : []),
    ],
    raw: { name: meta.name, attributes: meta.attributes, events: meta.events },
  }
}

const isAttempt = (span: TranscriptSpan) => span.metadata.kind === 'agent' && span.metadata.attempt !== null
const byStart = (a: TranscriptSpan, b: TranscriptSpan) => +a.startTime - +b.startTime

/** The spans under `parent` in the order they ran. A helper started by a tool call shows as that one row, its own steps beneath. */
function collect(parent: TranscriptSpan, depth: number, into: ReaderStep[], skip: (s: TranscriptSpan) => boolean) {
  for (const span of [...parent.children].sort(byStart)) {
    if (skip(span)) continue
    const folded = parent.metadata.kind === 'tool' && span.metadata.kind === 'agent' && !span.input
    if (!folded) into.push(spanStep(span, depth))
    collect(span, folded ? depth : depth + 1, into, skip)
  }
}

function groupOf(span: TranscriptSpan, skip: (s: TranscriptSpan) => boolean): ReaderGroup {
  const steps: ReaderStep[] = []
  collect(span, 0, steps, skip)
  const head = { ...spanStep(span, 0), kind: 'attempt' as const }
  return {
    id: span.id, title: head.text.verb, head, steps, reason: span.metadata.isError ? reasonOf(span) : null,
    state: span.metadata.inProgress ? 'running' : span.metadata.isError ? 'failed' : 'done',
  }
}

export function traceGaps(trace: TranscriptTrace): string[] {
  const { summary, spans } = trace
  const omitted = summary.contentSpansOmitted ?? spans.filter((s) => s.metadata.contentOmitted).length
  const unrecorded = spans.filter((s) => s.metadata.resultUnrecorded).length
  return [
    ...(summary.truncatedValues ? [`The server cut long text short in ${plural(summary.truncatedValues, 'step')}.`] : []),
    ...(omitted ? [`The server left the text out of ${plural(omitted, 'step')}.`] : []),
    ...(summary.spansOmitted ? [`${plural(summary.spansOmitted, 'step was', 'steps were')} left out.`] : []),
    ...(summary.transcriptTruncated ? ['The transcript was already cut when it was saved.'] : []),
    ...(unrecorded ? [`${plural(unrecorded, 'call has', 'calls have')} no recorded result.`] : []),
  ]
}

/** A reviewer's transcript: one group per attempt; the last attempt's prompt and answer are the transcript's. */
export function readerFromTrace(document: OpenTelemetryDocument, name: string): ReaderDoc | null {
  const trace = buildTranscriptTrace(document)
  if (!trace.roots.length) return null
  const attempts = trace.spans.filter(isAttempt).sort(byStart)
  const loose = trace.roots.filter((root) => !isAttempt(root)).map((root) => groupOf(root, isAttempt)).filter((g) => g.steps.length > 0
    || !attempts.length)
  const groups = [...attempts.map((span) => groupOf(span, () => false)), ...loose]
  const last = groups[attempts.length ? attempts.length - 1 : groups.length - 1]
  const steps = groups.flatMap((g) => g.steps)
  const said = last.steps.filter((s) => s.kind === 'say' && s.depth === 0 && s.output).at(-1)
  const root = trace.roots[0].metadata
  const sum = trace.summary
  const cached = sumTokens(steps.map((s) => s.tokens))
  const state: ReaderState = root.inProgress || last.state === 'running' ? 'running' : root.isError || last.state === 'failed' ? 'failed'
    : 'done'
  const cut = (step: ReaderStep, value: string | null) => !!value && step.gaps.length > 0
    && /antiphon: \d+ characters truncated/.test(value)
  const answer = last.head.output ?? (state === 'running' ? null : said?.output ?? null)
  return {
    masked: true, name, state, reason: last.reason, groups, steps, source: document, startMs: +trace.roots[0].startTime,
    gaps: traceGaps(trace),
    totals: {
      model: sum.model, costUsd: sum.costUsd, durationMs: sum.durationMs, exitCode: sum.exitCode,
      tokens: sum.inputTokens === null && sum.outputTokens === null ? null
        : { input: sum.inputTokens ?? 0, output: sum.outputTokens ?? 0, cacheRead: cached?.cacheRead ?? 0,
          cacheWrite: cached?.cacheWrite ?? 0 },
    },
    prompt: last.head.input ?? groups.find((g) => g.head.input)?.head.input ?? null, answer,
    promptCut: cut(last.head, last.head.input), answerCut: cut(last.head.output ? last.head : said ?? last.head, answer),
  }
}

// ------------------------------------------------------------------ what mattered

export interface Moment {
  id: string
  /** The step the moment points at. */
  stepId: string
  icon: StepIcon
  text: string
  tone: 'bad' | 'warn' | 'plain'
  startMs: number | null
}

const names = (steps: ReaderStep[]) => [...new Set(steps.map((s) => s.text.target))]

/** The steps that mattered, in order: attempts lost, files read and changed, tests, failures, helpers, findings. */
export function keyMoments(doc: ReaderDoc): Moment[] {
  const moments: Moment[] = []
  const add = (step: ReaderStep, text: string, tone: Moment['tone'] = 'plain', icon = step.text.icon, at = step.startMs) =>
    moments.push({ id: `${step.id}:${icon}`, stepId: step.id, icon, text, tone, startMs: at })
  for (const group of doc.groups) {
    if (group.state === 'failed') add(group.head, `${group.title} failed${group.reason ? `: ${group.reason}` : ''}`, 'bad', 'attempt',
      (group.head.startMs ?? 0) + (group.head.durationMs ?? 0))
    if (group.state === 'done' && group.reason) add(group.steps.at(-1) ?? group.head, `A turn ${group.reason}`, 'warn', 'say')
    if (group.state === 'stopped') add(group.steps.at(-1) ?? group.head, 'Stopped by a person', 'warn', 'person')
  }
  const files = (icon: StepIcon, one: string) => {
    const done = doc.steps.filter((s) => s.kind === 'tool' && s.text.icon === icon && !s.failed && s.text.full)
    if (!done.length) return
    const list = names(done)
    add(done[0], `${one} ${list.length === 1 ? list[0] : `${list.length} files: ${list.slice(0, 3).join(', ')}${list.length > 3
      ? ` and ${list.length - 3} more` : ''}`}`)
  }
  files('read', 'Read')
  files('edit', 'Changed')
  for (const step of doc.steps) {
    if (step.kind === 'helper' || (step.kind === 'tool' && step.text.icon === 'helper')) add(step, describeText(step.text), step.failed
      ? 'bad' : 'plain')
    else if (step.text.icon === 'test') add(step, describeText(step.text), step.text.bad ? 'bad' : 'plain')
    else if (step.failed) add(step, describeText(step.text), 'bad')
    else if (step.text.icon === 'answer') add(step, describeText(step.text), step.text.bad ? 'bad' : 'plain')
    if (step.shortened) add(step, step.shortened, 'warn', 'plan')
  }
  return moments.sort((a, b) => (a.startMs ?? 0) - (b.startMs ?? 0))
}
