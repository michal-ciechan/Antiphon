import type { ReviewTraceSpanLine, TraceAttributeValue } from '../../../../api/reviewTrace'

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
  costUsd: number | null
  model: string | null
  status: TraceStatus
  inProgress: boolean
  tasks: TraceTaskRef[]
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

function row(tree: TraceTree, node: TraceNode, depth: number): TraceRow {
  const { span } = node
  const a = span.attributes
  const code = span.status?.code
  // an instant span at the very end still gets the minimum width, drawn just before the end
  // multiply first: whole milliseconds then divide exactly where they can (20 000 ms of 100 000 is 20, not 20.000000000000004)
  const offsetPct = Math.min(((node.start - tree.start) * 100) / tree.totalMs, 100 - MIN_BAR_PCT)
  const widthPct = Math.min(100 - offsetPct, Math.max(MIN_BAR_PCT, ((node.end - node.start) * 100) / tree.totalMs))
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
    costUsd: numberAttr(a, 'gen_ai.usage.cost', 'antiphon.cost_usd'),
    model: stringAttr(a, 'gen_ai.response.model', 'gen_ai.request.model'),
    status: code === 'ok' ? 'ok' : code === 'error' ? 'error' : 'unset',
    inProgress: a['antiphon.in_progress'] === true || a['antiphon.run.open'] === true,
    tasks: taskRefs(span),
  }
}

/** Depth-first rows, skipping the descendants of collapsed spans. A span reached twice (a parent cycle) is drawn once. */
export function visibleRows(tree: TraceTree, collapsed: ReadonlySet<string>): TraceRow[] {
  const rows: TraceRow[] = []
  const seen = new Set<string>()
  const stack: { node: TraceNode; depth: number }[] = tree.roots.map((node) => ({ node, depth: 0 })).reverse()
  while (stack.length) {
    const { node, depth } = stack.pop()!
    if (seen.has(node.span.spanId)) continue
    seen.add(node.span.spanId)
    rows.push(row(tree, node, depth))
    if (collapsed.has(node.span.spanId)) continue
    for (let i = node.children.length - 1; i >= 0; i--) stack.push({ node: node.children[i], depth: depth + 1 })
  }
  return rows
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

export function fmtLatency(ms: number): string {
  if (ms < 1000) return `${Math.round(ms)}ms`
  const s = ms / 1000
  if (s < 60) return `${s.toFixed(s < 10 ? 1 : 0)}s`
  const whole = Math.round(s)
  const m = Math.floor(whole / 60)
  if (m < 60) return `${m}m ${whole % 60}s`
  return `${Math.floor(m / 60)}h ${m % 60}m`
}
