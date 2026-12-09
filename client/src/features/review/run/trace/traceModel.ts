import type { ReviewTraceSpanLine, TraceAttributeValue } from '../../../../api/reviewTrace'
import { axisPlacement, type AxisSpan, type TraceAxis, type WaitMarker } from '../../../trace-viewer/traceAxis'
import { costBasisNote, uncostedLabel, type CostLayout } from '../../../trace-viewer/traceCost'

/** GitHub #124: one reviewer task attempt behind an `invoke_agent` span (its `antiphon.agent_task` event). */
export interface TraceTaskRef {
  attempt: number
  taskId: string
}

export type TraceStatus = 'ok' | 'error' | 'unset'

export interface TraceNode {
  span: ReviewTraceSpanLine
  start: number
  end: number
  children: TraceNode[]
}

export interface TraceTree {
  roots: TraceNode[]
  /** the earliest span start (ms since epoch); bars are placed relative to it */
  start: number
  /** at least 1 ms, so an all-instant trace still divides */
  totalMs: number
  spanCount: number
}

/** One rendered waterfall row. */
export interface TraceRow {
  span: ReviewTraceSpanLine
  depth: number
  hasChildren: boolean
  /** bar position and size, percent of the whole trace */
  offsetPct: number
  widthPct: number
  latencyMs: number
  inputTokens: number | null
  outputTokens: number | null
  /** GitHub #166: a call's prompt-cache reads and writes, beside its uncached input. */
  cacheReadTokens: number | null
  cacheCreationTokens: number | null
  /** The span's own cost, else the server's roll-up of the spans below it. */
  costUsd: number | null
  /** GitHub #166: a transcript turn's price-table estimate (`antiphon.turn.cost_usd`). */
  turnCostUsd: number | null
  /** GitHub #166: `unpriced` when no price row priced the turn. */
  turnCostSource: string | null
  /** GitHub #166 / #136: a model-cache hit, with the saving and the run its answer was made in. */
  cacheHit: boolean
  cacheSavedUsd: number | null
  cacheOriginRunId: string | null
  model: string | null
  status: TraceStatus
  inProgress: boolean
  tasks: TraceTaskRef[]
  /** GitHub #169: "from → to" for a fallback span the node took. */
  fallback: string | null
  /** GitHub #215: a gate or wait collapsed out of the axis (waits hidden): drawn as a marker, not a bar. */
  waitMarker: WaitMarker | null
  /** GitHub #216 (cost layout): a span with no cost, drawn as a marker with "no cost" or "no price". */
  uncosted: { text: string; title: string } | null
  /** GitHub #216 (cost layout): "≈ by tokens" for a span sized by its tokens. */
  costNote: { text: string; title: string } | null
}

/** Rows drawn at first, and added by each "Show more"; a sessions trace can hold thousands of spans. */
export const TRACE_ROW_PAGE = 300

/** The narrowest bar drawn, in percent, so an instant span stays visible. */
export const MIN_BAR_PCT = 0.4

function time(iso: string): number {
  const ms = Date.parse(iso)
  return Number.isFinite(ms) ? ms : 0
}

function numberAttr(attributes: Record<string, TraceAttributeValue>, ...keys: string[]): number | null {
  for (const key of keys) {
    const value = attributes[key]
    if (typeof value === 'number' && Number.isFinite(value)) return value
  }
  return null
}

function stringAttr(attributes: Record<string, TraceAttributeValue>, ...keys: string[]): string | null {
  for (const key of keys) {
    const value = attributes[key]
    if (typeof value === 'string' && value) return value
  }
  return null
}

function firstOf(value: TraceAttributeValue | undefined): string | null {
  return Array.isArray(value) && value.length > 0 && value[0] ? value[0] : null
}

/**
 * Nests spans by `parentSpanId`. A span whose parent is not in the document (an execution's partial trace, or a parent
 * cut by a cap) becomes a root. Children are ordered by start, then name.
 */
export function buildTraceTree(spans: ReviewTraceSpanLine[]): TraceTree {
  const nodes = new Map<string, TraceNode>()
  for (const span of spans) {
    const start = time(span.startTime)
    nodes.set(span.spanId, { span, start, end: Math.max(start, time(span.endTime)), children: [] })
  }
  const roots: TraceNode[] = []
  for (const node of nodes.values()) {
    const parent = node.span.parentSpanId ? nodes.get(node.span.parentSpanId) : undefined
    if (parent && parent !== node) parent.children.push(node)
    else roots.push(node)
  }
  const order = (a: TraceNode, b: TraceNode) => a.start - b.start || a.span.name.localeCompare(b.span.name)
  for (const node of nodes.values()) node.children.sort(order)
  roots.sort(order)

  // a loop, not Math.min(...spread): a sessions trace can hold more spans than the argument limit
  let start = Infinity
  let end = -Infinity
  for (const node of nodes.values()) {
    start = Math.min(start, node.start)
    end = Math.max(end, node.end)
  }
  if (!nodes.size) return { roots, start: 0, totalMs: 1, spanCount: 0 }
  return { roots, start, totalMs: Math.max(1, end - start), spanCount: nodes.size }
}

/** The reviewer task attempts an `invoke_agent` span names in its `antiphon.agent_task` events. */
export function taskRefs(span: ReviewTraceSpanLine): TraceTaskRef[] {
  const refs: TraceTaskRef[] = []
  for (const event of span.events) {
    if (event.name !== 'antiphon.agent_task') continue
    const taskId = stringAttr(event.attributes, 'antiphon.agent_task.id')
    if (!taskId) continue
    refs.push({ attempt: numberAttr(event.attributes, 'antiphon.agent_task.attempt') ?? refs.length + 1, taskId })
  }
  return refs.sort((a, b) => a.attempt - b.attempt)
}

function row(tree: TraceTree, node: TraceNode, depth: number, axis?: TraceAxis, cost?: CostLayout): TraceRow {
  const { span } = node
  const a = span.attributes
  const code = span.status?.code
  // GitHub #216: in cost mode, bars follow the cost layout; a span without cost is an uncosted marker
  const cell = cost?.cells.get(span.spanId)
  const isUncosted = !!cost && (!cell || cell.uncosted !== null)
  const uncosted = isUncosted ? uncostedLabel(cell?.uncosted ?? 'no-cost', a) : null
  const costNote = cost && cell && !isUncosted ? costBasisNote(cell, cost) : null
  // GitHub #215: with waits hidden (time mode), bars sit on the re-based axis and a gate or wait leaves only its marker
  const waitMarker = !cost && axis?.hideWaits ? (axis.waitOf(span.spanId) ?? null) : null
  const placed = cost ? { offsetPct: cell?.offsetPct ?? 0, widthPct: cell?.widthPct ?? 0 } : axis?.hideWaits ? axisPlacement(axis, node) : null
  const marker = !!waitMarker || isUncosted
  // an instant span at the very end still gets the minimum width, drawn just before the end
  // multiply first: whole milliseconds then divide exactly where they can (20 000 ms of 100 000 is 20, not 20.000000000000004)
  const offsetPct = placed
    ? Math.min(placed.offsetPct, marker ? 100 : 100 - MIN_BAR_PCT)
    : Math.min(((node.start - tree.start) * 100) / tree.totalMs, 100 - MIN_BAR_PCT)
  const widthPct = marker
    ? 0
    : Math.min(100 - offsetPct, Math.max(MIN_BAR_PCT, placed ? placed.widthPct : ((node.end - node.start) * 100) / tree.totalMs))
  return {
    span,
    depth,
    hasChildren: node.children.length > 0,
    offsetPct,
    widthPct: Math.max(0, widthPct),
    latencyMs: typeof span.durationMs === 'number' ? span.durationMs : node.end - node.start,
    // leaves carry gen_ai.usage.*; the run row carries only the antiphon.* roll-ups (so a backend does not sum twice)
    inputTokens: numberAttr(a, 'gen_ai.usage.input_tokens', 'antiphon.usage.input_tokens'),
    outputTokens: numberAttr(a, 'gen_ai.usage.output_tokens', 'antiphon.usage.output_tokens'),
    cacheReadTokens: numberAttr(a, 'gen_ai.usage.cache_read.input_tokens'),
    cacheCreationTokens: numberAttr(a, 'gen_ai.usage.cache_creation.input_tokens'),
    // GitHub #166: the run row's cost is the server's roll-up of every execution (reviewers included)
    costUsd: numberAttr(a, 'gen_ai.usage.cost', 'antiphon.cost_usd'),
    turnCostUsd: numberAttr(a, 'antiphon.turn.cost_usd'),
    turnCostSource: stringAttr(a, 'antiphon.turn.cost_source'),
    cacheHit: a['antiphon.cache.status'] === 'hit',
    cacheSavedUsd: numberAttr(a, 'antiphon.cache.saved_usd'),
    cacheOriginRunId: stringAttr(a, 'antiphon.cache.origin.run_id'),
    // GitHub #166: the run row names its costliest model (`antiphon.models`, the same with sessions on or off)
    model: stringAttr(a, 'gen_ai.response.model', 'gen_ai.request.model') ?? firstOf(a['antiphon.models']),
    status: code === 'ok' ? 'ok' : code === 'error' ? 'error' : 'unset',
    inProgress: a['antiphon.in_progress'] === true || a['antiphon.run.open'] === true,
    tasks: taskRefs(span),
    fallback: fallbackOf(span),
    waitMarker,
    uncosted,
    costNote,
  }
}

/**
 * Depth-first rows, skipping the descendants of collapsed spans. A span reached twice (a parent cycle) is drawn once.
 * GitHub #215: with an `axis` whose waits are hidden, bars are placed on the re-based axis. GitHub #216: with a `cost`
 * layout, bars follow it and siblings are ordered costliest first.
 */
export function visibleRows(tree: TraceTree, collapsed: ReadonlySet<string>, axis?: TraceAxis, cost?: CostLayout): TraceRow[] {
  const rows: TraceRow[] = []
  const seen = new Set<string>()
  const order = (nodes: TraceNode[]) => (cost ? [...nodes].sort((x, y) => cost.compare(x.span.spanId, y.span.spanId)) : nodes)
  const stack: { node: TraceNode; depth: number }[] = order(tree.roots).map((node) => ({ node, depth: 0 })).reverse()
  while (stack.length) {
    const { node, depth } = stack.pop()!
    if (seen.has(node.span.spanId)) continue
    seen.add(node.span.spanId)
    rows.push(row(tree, node, depth, axis, cost))
    if (collapsed.has(node.span.spanId)) continue
    const children = order(node.children)
    for (let i = children.length - 1; i >= 0; i--) stack.push({ node: children[i], depth: depth + 1 })
  }
  return rows
}

/** GitHub #215 / #216: the JSONL spans in the axis and cost layouts' form. */
export function jsonlAxisSpans(spans: readonly ReviewTraceSpanLine[]): AxisSpan[] {
  return spans.map((span) => {
    const start = time(span.startTime)
    return {
      id: span.spanId,
      parentId: span.parentSpanId && span.parentSpanId !== span.spanId ? span.parentSpanId : null,
      name: span.name,
      start,
      end: Math.max(start, time(span.endTime)),
      attributes: span.attributes,
    }
  })
}

/** Every span id with children, for "Collapse all". */
export function parentSpanIds(tree: TraceTree): string[] {
  const ids: string[] = []
  const stack = [...tree.roots]
  const seen = new Set<string>()
  while (stack.length) {
    const node = stack.pop()!
    if (seen.has(node.span.spanId)) continue
    seen.add(node.span.spanId)
    if (node.children.length) ids.push(node.span.spanId)
    stack.push(...node.children)
  }
  return ids
}

/** GitHub #169: the execution artifact attempt that kept a model call's request (`input`) and response or error body (`output`). */
export interface CallArtifactLink {
  executionId: string
  attempt: number
  parts: ('input' | 'output')[]
  /**
   * GitHub #171: the call's own record (present when the span names `antiphon.call.id` and the record was kept): the call id
   * and its exact request (`call-{id}-request`) and raw response or error body (`call-{id}-response`) parts.
   */
  call?: { id: string; request: `call-${string}` | null; response: `call-${string}` | null }
}

/**
 * GitHub #169: a call span's link to its retained artifacts (`antiphon.artifact.execution_id`, `.attempt` and `.parts`), or
 * null when the span names none. Only the request and response parts are linked; transcripts have their own views.
 * GitHub #171: a span with `antiphon.call.id` whose record parts were kept also links them.
 */
export function callArtifactLink(attributes: Record<string, unknown>): CallArtifactLink | null {
  const executionId = attributes['antiphon.artifact.execution_id']
  const raw = attributes['antiphon.artifact.attempt']
  const attempt = typeof raw === 'number' ? raw : typeof raw === 'string' ? Number(raw) : NaN
  if (typeof executionId !== 'string' || !executionId || !Number.isInteger(attempt) || attempt < 1) return null
  const listed = attributes['antiphon.artifact.parts']
  const named = Array.isArray(listed) ? listed.filter((part): part is string => typeof part === 'string') : ['input', 'output']
  const parts = (['input', 'output'] as const).filter((part) => named.includes(part))
  const callId = attributes['antiphon.call.id']
  const hex = typeof callId === 'string' ? callId.replace(/-/g, '').toLowerCase() : ''
  const kept = (suffix: string): `call-${string}` | null => {
    const part = `call-${hex}${suffix}` as const
    return hex && named.includes(part) ? part : null
  }
  const call = typeof callId === 'string' && hex ? { id: callId, request: kept('-request'), response: kept('-response') } : null
  if (call && (call.request || call.response)) return { executionId, attempt, parts, call }
  return parts.length ? { executionId, attempt, parts } : null
}

/** GitHub #169: a fallback span's "from → to" (`antiphon.fallback.from` / `.to`), or null for any other span. */
export function fallbackOf(span: ReviewTraceSpanLine): string | null {
  const to = stringAttr(span.attributes, 'antiphon.fallback.to')
  return to ? `${stringAttr(span.attributes, 'antiphon.fallback.from') ?? '?'} → ${to}` : null
}

export function fmtLatency(ms: number): string {
  if (ms < 1000) return `${Math.round(ms)}ms`
  const s = ms / 1000
  if (s < 60) return `${s.toFixed(s < 10 ? 1 : 0)}s`
  const whole = Math.round(s)
  const m = Math.floor(whole / 60)
  if (m < 60) return `${m}m ${whole % 60}s`
  return `${Math.floor(m / 60)}h ${m % 60}m`
}
