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

/**
 * GitHub #166: a call's input as `uncached + cache read + cache write` ("2 + 2.4k read + 10.9k write"); a cache part that
 * is absent or zero is left out, so a call without prompt caching reads as before ("12.3k").
 */
export function formatInputTokens(input: number | null, cacheRead: number | null, cacheWrite: number | null): string {
  const parts = [formatTokens(input ?? 0)]
  if (cacheRead !== null && cacheRead > 0) parts.push(`${formatTokens(cacheRead)} read`)
  if (cacheWrite !== null && cacheWrite > 0) parts.push(`${formatTokens(cacheWrite)} write`)
  return parts.join(' + ')
}

/** "12.3k in / 450 out" (with the cache parts, GitHub #166) or null when the span reports no tokens. */
export function formatSpanTokens(span: TranscriptSpan): string | null {
  const { inputTokens, outputTokens, cacheReadTokens, cacheCreationTokens } = span.metadata
  if (inputTokens === null && outputTokens === null && cacheReadTokens === null && cacheCreationTokens === null) return null
  return `${formatInputTokens(inputTokens, cacheReadTokens, cacheCreationTokens)} in / ${formatTokens(outputTokens ?? 0)} out`
}

/**
 * GitHub #166: what a span's cost reads as: its own or rolled-up cost; else a turn's price-table estimate (`~$0.069`);
 * else "no price" for a turn no price row covers; null when the span has no cost at all.
 */
export function spanCostLabel(meta: TranscriptSpan['metadata']): { text: string; title: string } | null {
  if (meta.costUsd !== null) return { text: formatCost(meta.costUsd), title: `cost $${meta.costUsd}` }
  if (meta.turnCostUsd !== null)
    return {
      text: `~${formatCost(meta.turnCostUsd)}`,
      title: `estimated from the price table${meta.turnPrice ? ` (${meta.turnPrice})` : ''}: $${meta.turnCostUsd}`,
    }
  if (meta.turnCostSource === 'unpriced') return { text: 'no price', title: 'No Review:Providers price row prices this model' }
  return null
}

/** GitHub #166 / #136: "cache hit · saved $0.210 · from run 1a2b3c4d" for a span answered from the model cache, else null. */
export function cacheHitLabel(meta: TranscriptSpan['metadata']): string | null {
  if (!meta.cacheHit) return null
  const parts = ['cache hit']
  if (meta.cacheSavedUsd !== null && meta.cacheSavedUsd > 0) parts.push(`saved ${formatCost(meta.cacheSavedUsd)}`)
  if (meta.cacheOriginRunId) parts.push(`from run ${meta.cacheOriginRunId.slice(0, 8)}`)
  return parts.join(' · ')
}

/** A cache hit that reports no tokens and no cost: its zeros are not drawn, the cache-hit label says what happened. */
export function hidesZeroUsage(meta: TranscriptSpan['metadata']): boolean {
  return meta.cacheHit
    && !meta.inputTokens && !meta.outputTokens && !meta.cacheReadTokens && !meta.cacheCreationTokens
    && !meta.costUsd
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

/**
 * Where a tree row's timeline bar sits, in percent. GitHub #215: a gate or wait collapsed out of the axis is drawn as a
 * hatched `marker` (with its label) instead of a bar.
 */
export type TimelineMark = {
  start: number
  width: number
  marker?: { label: string; title: string; open?: boolean }
  /** GitHub #216: a note beside the bar ("≈ by tokens" for a span sized by its tokens). */
  note?: { label: string; title: string }
}

/**
 * GitHub #169: what a failed span's error callout reads: a model call's outcome, its HTTP status and its enumerated
 * reason ("rejected · HTTP 400 · max_tokens_exceeded"); otherwise the error type and the status message. Repeated parts
 * are shown once, so an older span reads "rejected", not "rejected · rejected".
 */
export function errorDetailLine(meta: TranscriptSpan['metadata']): string {
  const attrs = meta.attributes
  const text = (key: string) => (typeof attrs[key] === 'string' && attrs[key] !== '' ? (attrs[key] as string) : null)
  const status = attrs['http.response.status_code']
  const httpStatus = typeof status === 'number' || (typeof status === 'string' && status !== '') ? `HTTP ${status}` : null
  const outcome = text('antiphon.call.outcome')
  const parts = outcome
    ? [outcome, httpStatus, text('antiphon.error.reason') ?? meta.errorType, meta.statusMessage]
    : [meta.errorType, httpStatus, meta.statusMessage]
  parts.push(meta.exitCode !== null ? `exit code ${meta.exitCode}` : null)
  const shown: string[] = []
  for (const part of parts) if (part && !shown.includes(part)) shown.push(part)
  return shown.join(' · ') || 'error'
}

/** GitHub #169: "luna → openai: timeout" for a fallback span (`antiphon.fallback.*`), else null. */
export function fallbackLabel(attributes: Record<string, TraceAttrValue>): string | null {
  const to = attributes['antiphon.fallback.to']
  if (typeof to !== 'string' || !to) return null
  const from = typeof attributes['antiphon.fallback.from'] === 'string' ? attributes['antiphon.fallback.from'] : '?'
  return `${from} → ${to}`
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
  'antiphon.fallback': 'Fallback',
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
