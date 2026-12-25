/** What a run download carries (`include` of `GET /api/review-runs/{id}/artifacts.zip`). */
export type ReviewDownloadKind = 'inputs' | 'outputs' | 'transcripts' | 'trace' | 'decisions'

export const REVIEW_DOWNLOAD_KINDS: readonly { value: ReviewDownloadKind; label: string; description: string }[] = [
  { value: 'inputs', label: 'Inputs', description: 'Briefs, context packs, prompt spans and model-call requests' },
  { value: 'outputs', label: 'Outputs', description: 'Answers, structured output, the full summary, model-call responses' },
  { value: 'transcripts', label: 'Transcripts', description: 'Retained agent transcripts, normalised and native' },
  { value: 'trace', label: 'Trace', description: 'OTLP JSON trace of each execution, transcript text included' },
  { value: 'decisions', label: 'Decisions and logic', description: 'The step, its routes, and each decision, score, approval reason and timing' },
]

export const ALL_REVIEW_DOWNLOAD_KINDS: readonly ReviewDownloadKind[] = REVIEW_DOWNLOAD_KINDS.map((kind) => kind.value)
const ALL = ALL_REVIEW_DOWNLOAD_KINDS

/**
 * What a download takes: executions by id, steps by workflow node id (every execution of each), narrowed to one iteration
 * or one agent (item). An empty target is the whole run.
 */
export type ReviewDownloadTarget = {
  executions?: readonly string[]
  nodes?: readonly string[]
  iteration?: number
  item?: string | null
}

/** The zip's URL: a plain link, so the browser saves the file. `include` is left out when every kind is picked. */
export function reviewDownloadUrl(runId: string, target: ReviewDownloadTarget, include: readonly ReviewDownloadKind[] = ALL): string {
  const params = new URLSearchParams()
  for (const id of target.executions ?? []) params.append('execution', id)
  for (const node of target.nodes ?? []) params.append('node', node)
  if (target.iteration !== undefined) params.set('iteration', String(target.iteration))
  if (target.item) params.set('item', target.item)
  if (include.length < ALL.length) params.set('include', ALL.filter((kind) => include.includes(kind)).join(','))
  const query = params.toString()
  return `/api/review-runs/${encodeURIComponent(runId)}/artifacts.zip${query ? `?${query}` : ''}`
}
