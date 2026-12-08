/**
 * GitHub #199: links to the full-width transcript page of one execution,
 * `/reviews/{runId}/executions/{executionId}/transcript?attempt=N&content=true`. The page keeps its state in the URL, so a
 * link pasted into a PR thread or chat opens the same view (after sign-in when sign-in is on).
 */

export const TRANSCRIPT_ROUTE = '/reviews/:runId/executions/:executionId/transcript'

export interface TranscriptPageState {
  /** one attempt; null shows every retained attempt */
  attempt?: number | null
  /** "Show content" */
  content?: boolean
}

/** The page's path on this site. */
export function transcriptPagePath(runId: string, executionId: string, state: TranscriptPageState = {}): string {
  const params = new URLSearchParams()
  if (state.attempt && state.attempt > 0) params.set('attempt', String(state.attempt))
  if (state.content) params.set('content', 'true')
  const query = params.toString()
  return `/reviews/${encodeURIComponent(runId)}/executions/${encodeURIComponent(executionId)}/transcript${query ? `?${query}` : ''}`
}

/** `?attempt=N` as a whole number of 1 or more, else null (every attempt). */
export function parseAttempt(raw: string | null): number | null {
  if (!raw || !/^\d+$/.test(raw)) return null
  const attempt = Number(raw)
  return Number.isSafeInteger(attempt) && attempt >= 1 ? attempt : null
}

function text(value: unknown): string | null {
  return typeof value === 'string' && value ? value : null
}

function whole(value: unknown): number | null {
  const n = typeof value === 'number' ? value : typeof value === 'string' ? Number(value) : NaN
  return Number.isInteger(n) && n >= 1 ? n : null
}

/**
 * GitHub #199: which execution (and attempt) a trace span belongs to, from the span's attributes and then its ancestors',
 * nearest first. Execution: `antiphon.artifact.execution_id` (a model call) or `antiphon.node.execution_id` (a node or
 * attempt span). Attempt: the nearest `antiphon.artifact.attempt` or `antiphon.attempt` at or below the execution's span;
 * null (every attempt) when none. Null for a span outside any execution (the run and iteration spans).
 */
export function spanTranscriptTarget(chain: readonly Record<string, unknown>[]): { executionId: string; attempt: number | null } | null {
  let attempt: number | null = null
  for (const attributes of chain) {
    attempt ??= whole(attributes['antiphon.artifact.attempt']) ?? whole(attributes['antiphon.attempt'])
    const executionId = text(attributes['antiphon.artifact.execution_id']) ?? text(attributes['antiphon.node.execution_id'])
    if (executionId) return { executionId, attempt }
  }
  return null
}
