/**
 * GitHub #147: formatting and constants for the trace viewer (kept out of the .tsx files so they export components
 * only). Durations use AgentPrism's `formatDuration` (`@evilmartians/agent-prism-data`, MIT; see ./LICENSE).
 */
import { formatDuration } from '@evilmartians/agent-prism-data'
import type { TranscriptSpan, TranscriptSpanKind, TraceAttrValue } from './traceModel'

export { formatDuration }

/** One tree row's height in px; the virtualised list positions rows by it. */
export const TRACE_ROW_HEIGHT = 30
/** Indent per nesting level, px. */
export const TRACE_INDENT = 16
/** The tree's default viewport height, px. */
export const TRACE_TREE_HEIGHT = 460

/** Labels and Mantine colors per span kind (AgentPrism's category badges and timeline colors, mapped to the theme). */
export const SPAN_KIND_META: Record<TranscriptSpanKind, { label: string; color: string }> = {
  agent: { label: 'Agent', color: 'grape' },
  chat: { label: 'LLM', color: 'blue' },
  tool: { label: 'Tool', color: 'teal' },
  other: { label: 'Span', color: 'gray' },
}

export function formatTokens(n: number): string {
  if (n >= 1_000_000) return `${(n / 1_000_000).toFixed(2)}M`
  if (n >= 1000) return `${(n / 1000).toFixed(n >= 100_000 ? 0 : 1)}k`
  return String(Math.round(n))
}

export function formatCost(usd: number): string {
  if (usd === 0) return '$0'
  if (usd < 0.01) return `$${usd.toFixed(4)}`
  return `$${usd.toFixed(usd < 1 ? 3 : 2)}`
}

/** "12.3k in / 450 out" or null when the span reports no tokens. */
export function formatSpanTokens(span: TranscriptSpan): string | null {
  const { inputTokens, outputTokens } = span.metadata
  if (inputTokens === null && outputTokens === null) return null
  return `${formatTokens(inputTokens ?? 0)} in / ${formatTokens(outputTokens ?? 0)} out`
}

export function spanDurationMs(span: Pick<TranscriptSpan, 'startTime' | 'endTime'>): number {
  return Math.max(0, +span.endTime - +span.startTime)
}

/** Where a span sits on the trace's time axis, as percentages (AgentPrism's `getTimelineData`, clamped). */
export function timelinePlacement(span: Pick<TranscriptSpan, 'startTime' | 'endTime'>, minStart: number, maxEnd: number) {
  const range = Math.max(1, maxEnd - minStart)
  const start = Math.min(100, Math.max(0, ((+span.startTime - minStart) / range) * 100))
  const width = Math.max(0.5, Math.min(100 - start, (spanDurationMs(span) / range) * 100))
  return { start, width }
}

export function attrText(value: TraceAttrValue): string {
  if (value === null) return 'null'
  if (Array.isArray(value)) return value.join(', ')
  return String(value)
}

/** Labels for the span events the Antiphon export writes; others show their raw name. */
export const EVENT_LABELS: Record<string, string> = {
  'antiphon.user_prompt': 'Prompt',
  'antiphon.meta_prompt': 'Meta prompt',
  'antiphon.thinking': 'Thinking',
  'antiphon.turn_end': 'Turn end',
  'antiphon.compaction': 'Compaction',
  'antiphon.compaction.summary': 'Compaction summary',
  'antiphon.error': 'Error',
  'antiphon.tool.orphan_result': 'Orphan tool result',
  'antiphon.transcript.gap': 'Transcript gap',
  'antiphon.trace.truncated': 'Trace truncated',
  'antiphon.session_restart': 'Session restart',
  'antiphon.agent_session': 'Agent session',
  'antiphon.agent_task': 'Agent task',
  'antiphon.session.truncated': 'Session truncated',
}

/** Event attribute keys that hold text (shown as a block, not a table cell). */
export const EVENT_TEXT_KEYS = ['antiphon.prompt.text', 'antiphon.compaction.summary_text', 'antiphon.error'] as const

/** Attribute keys that are content (shown on the In/Out, Thinking and Diff tabs, not the attribute table). */
export const CONTENT_ATTRIBUTE_KEYS = new Set([
  'input.value',
  'output.value',
  'input.mime_type',
  'output.mime_type',
  'antiphon.thinking.text',
  'antiphon.tool.diff',
])

/** The visible marker the server puts inside a value it cut (`\n…[antiphon: N characters truncated]…\n`). */
export const TRUNCATION_MARKER = /…\[antiphon: (\d+) characters truncated\]…/

export function prettyJson(text: string): string {
  try {
    return JSON.stringify(JSON.parse(text), null, 2)
  } catch {
    return text
  }
}
