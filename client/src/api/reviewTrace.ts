import type { OpenTelemetryDocument } from '@evilmartians/agent-prism-types'
import { apiGet, apiGetText } from './client'

/**
 * GitHub #112 / #124: a review run as one trace, read as JSONL (`GET /api/review-runs/{id}/trace?format=jsonl`): one
 * `type: trace` header line, then one `type: span` line per span with flat attributes. `sessions=true` (GitHub #127)
 * adds each delegated reviewer's session transcript as `chat` and `execute_tool` spans under its `invoke_agent` span.
 */
export type TraceAttributeValue = string | number | boolean | string[]

export interface ReviewTraceHeader {
  type: 'trace'
  schema: string
  traceId: string
  runId: string
  exportedAt: string
  spanCount: number
}

export interface ReviewTraceEventLine {
  name: string
  time: string
  attributes: Record<string, TraceAttributeValue>
}

export interface ReviewTraceSpanLine {
  type: 'span'
  traceId: string
  spanId: string
  parentSpanId: string | null
  name: string
  kind: 'internal' | 'client' | (string & {})
  startTime: string
  endTime: string
  durationMs: number
  status: { code: 'ok' | 'error' | 'unset' | (string & {}); message?: string }
  attributes: Record<string, TraceAttributeValue>
  events: ReviewTraceEventLine[]
}

export interface ReviewTraceDocument {
  header: ReviewTraceHeader | null
  spans: ReviewTraceSpanLine[]
}

/** Parses the JSONL export; blank lines are skipped and unknown line types ignored. */
export function parseReviewTraceJsonl(text: string): ReviewTraceDocument {
  let header: ReviewTraceHeader | null = null
  const spans: ReviewTraceSpanLine[] = []
  for (const raw of text.split('\n')) {
    const line = raw.trim()
    if (!line) continue
    const value = JSON.parse(line) as { type?: string }
    if (value.type === 'trace') header = value as ReviewTraceHeader
    else if (value.type === 'span') {
      const span = value as ReviewTraceSpanLine
      spans.push({ ...span, attributes: span.attributes ?? {}, events: span.events ?? [], parentSpanId: span.parentSpanId ?? null })
    }
  }
  return { header, spans }
}

export function reviewRunTraceUrl(runId: string, format: 'otlp' | 'jsonl', sessions: boolean, content = false): string {
  const params = new URLSearchParams({ format })
  if (sessions) params.set('sessions', 'true')
  if (content) params.set('content', 'true')
  return `/review-runs/${encodeURIComponent(runId)}/trace?${params.toString()}`
}

export async function getReviewRunTrace(runId: string, sessions: boolean): Promise<ReviewTraceDocument> {
  return parseReviewTraceJsonl(await apiGetText(reviewRunTraceUrl(runId, 'jsonl', sessions)))
}

/**
 * GitHub #147: the run trace as OTLP/JSON for the span tree. `sessions=true` nests reviewer session transcripts and
 * one-shot reviewers' retained attempts; `content=true` adds their redacted, capped text.
 */
export async function getReviewRunOtlpTrace(runId: string, sessions: boolean, content: boolean): Promise<OpenTelemetryDocument> {
  return apiGet<OpenTelemetryDocument>(reviewRunTraceUrl(runId, 'otlp', sessions, content))
}

/**
 * Under the run's key (`reviewEngineKeys.run`), so a `ReviewRunChanged` refetches the trace while the Trace tab is open;
 * a closed tab's query is only marked stale.
 */
export const reviewTraceKeys = {
  run: (runId: string, sessions: boolean) => ['reviewRun', runId, 'trace', sessions] as const,
  otlp: (runId: string, sessions: boolean, content: boolean) => ['reviewRun', runId, 'trace', 'otlp', sessions, content] as const,
  /** GitHub #199: `attempt` null is every retained attempt (the node panel); a number is one (the full-width page). */
  execution: (runId: string, executionId: string, content: boolean, attempt: number | null = null) =>
    ['reviewRun', runId, 'executionTrace', executionId, content, attempt ?? 'all'] as const,
}

/** GitHub #124: the external viewer's link for one trace, from the `Review:Trace:ViewerUrl` template. */
export function traceViewerHref(template: string | null | undefined, traceId: string): string | null {
  if (!template) return null
  return template.split('{traceId}').join(encodeURIComponent(traceId))
}
