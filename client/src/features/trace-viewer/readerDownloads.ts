import { describeText } from './readerText'
import type { ReaderDoc, ReaderStep } from './readerModel'

/** What each downloaded file holds. Text goes out exactly as the server sent it. */
export interface ReaderFile {
  name: string
  type: string
  text: string
}

const isJson = (text: string) => {
  if (!/^\s*[[{]/.test(text)) return false
  try {
    JSON.parse(text)
    return true
  } catch {
    return false
  }
}

const slug = (text: string) => text.toLowerCase().replace(/[^a-z0-9]+/g, '-').replace(/^-|-$/g, '').slice(0, 60)

export function rawFile(name: string, text: string): ReaderFile {
  return isJson(text) ? { name: `${name}.json`, type: 'application/json', text } : { name: `${name}.txt`, type: 'text/plain', text }
}
const jsonFile = (name: string,
  value: unknown): ReaderFile => ({ name: `${name}.json`, type: 'application/json', text: JSON.stringify(value, null, 2) })
const iso = (ms: number | null) => (ms === null ? null : new Date(ms).toISOString())

export const promptFile = (doc: ReaderDoc, text = doc.prompt) => (text === null ? null : rawFile(`${doc.name}-prompt`, text))
export const answerFile = (doc: ReaderDoc, text = doc.answer) => (text === null ? null : rawFile(`${doc.name}-final-output`, text))

/** Calls are what went out and came back: model turns, tool calls, helpers and attempts. */
export const callsOf = (doc: ReaderDoc): ReaderStep[] =>
  doc.groups.flatMap((g) => [...(g.head.kind === 'attempt' ? [g.head] : []),
    ...g.steps.filter((s) => s.kind !== 'note' && s.kind !== 'queued')])

const asRecord = (step: ReaderStep, n: number) => ({
  n, kind: step.kind === 'say' || step.kind === 'thinking' ? 'model' : step.kind, tool: step.toolName, what: describeText(step.text),
    model: step.model,
  startedAt: iso(step.startMs), durationMs: step.durationMs, failed: step.failed, running: step.running, tokens: step.tokens,
    cost: step.cost?.text ?? null,
  input: step.input, output: step.output, thinking: step.thinking, diff: step.diff,
  ...Object.fromEntries(step.extra.map((e) => [e.name, e.text])),
  missing: step.gaps,
})

/** Every call with its raw input and output, in order. */
export const callsFile = (doc: ReaderDoc): ReaderFile =>
  jsonFile(`${doc.name}-calls`, {
    transcript: doc.name, keysMasked: doc.masked, missing: doc.gaps,
    calls: callsOf(doc).map((step, i) => asRecord(step, i + 1)),
  })

/** The whole transcript: prompt, final output, every step, and the server's own data untouched under `source`. */
export const everythingFile = (doc: ReaderDoc): ReaderFile =>
  jsonFile(`${doc.name}-everything`, {
    transcript: doc.name, state: doc.state, reason: doc.reason, startedAt: iso(doc.startMs),
    keysMasked: doc.masked, missing: doc.gaps, prompt: doc.prompt,
      finalOutput: doc.answer,
    groups: doc.groups.map((g) => ({
      title: g.title, state: g.state, reason: g.reason, ...asRecord(g.head, 0), n: undefined,
      steps: g.steps.map((s) => asRecord(s, doc.steps.indexOf(s) + 1)),
    })),
    source: doc.source,
  })

const fence = (text: string) => {
  const ticks = '`'.repeat(Math.max(3, ...[...text.matchAll(/`+/g)].map((m) => m[0].length + 1)))
  return `${ticks}\n${text}\n${ticks}`
}

/** The transcript to read from top to bottom, as Markdown. */
export function readableFile(doc: ReaderDoc): ReaderFile {
  const out = [`# ${doc.name}`, '', ...doc.gaps.map((g) => `> ${g}`)]
  const part = (title: string, text: string | null) => text && out.push('', `**${title}**`, '', fence(text))
  if (doc.answer) out.push('', '## Final output', '', fence(doc.answer))
  for (const group of doc.groups) {
    out.push('', `## ${group.title || describeText(group.head.text)}`)
    if (group.reason) out.push('', `Failed: ${group.reason}`)
    part('Prompt', group.head.input)
    for (const step of group.steps) {
      out.push('', `### ${describeText(step.text)}`)
      part('Thinking', step.thinking)
      part('Input', step.input)
      part('Output', step.output)
      for (const extra of step.extra) part(extra.name, extra.text)
    }
    for (const extra of group.head.extra) part(extra.name, extra.text)
  }
  return { name: `${doc.name}.md`, type: 'text/markdown', text: `${out.join('\n')}\n` }
}

export type StepPart = 'input' | 'output' | 'thinking' | 'diff' | 'all'

/** One part of one step, raw; `all` is the step with everything the server sent for it. Null when there is nothing to save. */
export function stepFile(doc: ReaderDoc, step: ReaderStep, part: StepPart): ReaderFile | null {
  const at = doc.steps.indexOf(step) + 1
  const label = step.toolName ?? { say: 'model', thinking: 'model', helper: 'helper', queued: 'message', note: 'note',
    attempt: step.text.verb, turn: 'turn', tool: 'tool' }[step.kind]
  const name = [doc.name, at > 0 ? `step-${String(at).padStart(2, '0')}` : null, slug(label)].filter(Boolean).join('-')
  if (part === 'all') return jsonFile(name, { ...asRecord(step, at), source: step.raw })
  const text = step[part]
  return text === null ? null : rawFile(`${name}-${part}`, text)
}

export const fileSize = (text: string) => {
  const bytes = new Blob([text]).size
  return bytes < 1000 ? `${bytes} B` : bytes < 1_000_000 ? `${(bytes / 1000).toFixed(bytes < 10_000 ? 1 : 0)} kB`
    : `${(bytes / 1_000_000).toFixed(1)} MB`
}

export function saveFile(file: ReaderFile) {
  const url = URL.createObjectURL(new Blob([file.text], { type: `${file.type};charset=utf-8` }))
  const link = document.createElement('a')
  link.href = url
  link.download = file.name
  link.click()
  // Safari reads the blob after the click returns.
  setTimeout(() => URL.revokeObjectURL(url), 1000)
}
