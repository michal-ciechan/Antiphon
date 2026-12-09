/**
 * GitHub #216: the Trace tab's cost mode. Spans are sized by their USD cost as a share of the run's cost, stacked under
 * their parent like an icicle chart, costliest first among siblings; and the run's cost is rolled up per node name, per
 * reviewer and per round.
 *
 * A span's cost is its own `gen_ai.usage.cost`, else `antiphon.cost_usd` (the server's roll-up, GitHub #166), else a
 * transcript turn's price-table estimate (`antiphon.turn.cost_usd`). A span with tokens but no price is sized by its tokens
 * at the run's average USD per token and labelled "estimated by tokens"; when nothing in the trace is priced, the whole
 * layout is by tokens. A span with neither cost nor tokens is uncosted, and the layout tells a missing price (a model call
 * nobody priced) apart from a step that has no cost (code, join, gate, wait, cache hit).
 */
import type { AxisSpan } from './traceAxis'

/** The Trace tab's layout: bars by time (today's) or by cost (`?layout=cost`). */
export type TraceLayout = 'time' | 'cost'

/** How a span's own measure was found: its USD cost, a price-table estimate, or its tokens. */
export type CostBasis = 'usd' | 'estimate' | 'tokens'

/** Why a span has no width: no price for a model call, or a step with no model cost at all. */
export type Uncosted = 'unpriced' | 'no-cost'

export type CostCell = {
  /** The layout measure (USD, or tokens when the layout is by tokens): the span's own, else its children's sum. */
  value: number | null
  /** The basis of the span's own measure; null when it is its children's sum or there is none. */
  basis: CostBasis | null
  /** Set when the span is drawn as an uncosted marker (no measure, or a measure of 0). */
  uncosted: Uncosted | null
  offsetPct: number
  widthPct: number
  /** The span's measure as a percentage of the run's; null when it has none. */
  sharePct: number | null
  tokens: number | null
}

export type CostLayout = {
  /** `usd` when anything in the trace is priced, else `tokens`. */
  unit: 'usd' | 'tokens'
  /** The run's measure: the roots' sum. */
  total: number
  /** USD per token used for token estimates; null when nothing priced carries tokens. */
  usdPerToken: number | null
  cells: Map<string, CostCell>
  /** Costliest first; uncosted last; ties keep their time order. */
  compare(a: string, b: string): number
}

function num(attributes: Record<string, unknown>, key: string): number | null {
  const value = attributes[key]
  if (typeof value === 'number' && Number.isFinite(value)) return value
  if (typeof value === 'string' && value.trim() !== '' && Number.isFinite(Number(value))) return Number(value)
  return null
}

/** A span's own USD cost: `gen_ai.usage.cost`, else `antiphon.cost_usd` (a parent's roll-up); null when it has neither. */
export function spanUsd(attributes: Record<string, unknown>): number | null {
  return num(attributes, 'gen_ai.usage.cost') ?? num(attributes, 'antiphon.cost_usd')
}

/** A call's own tokens (`gen_ai.usage.*` input + output, else `llm.token_count.total`); null when it reports none. */
export function callTokens(attributes: Record<string, unknown>): number | null {
  const input = num(attributes, 'gen_ai.usage.input_tokens')
  const output = num(attributes, 'gen_ai.usage.output_tokens')
  if (input !== null || output !== null) return (input ?? 0) + (output ?? 0)
  return num(attributes, 'llm.token_count.total')
}

/** A span's tokens: its own call's, else the `antiphon.usage.*` roll-up a parent keeps. */
function spanTokens(attributes: Record<string, unknown>): number | null {
  const own = callTokens(attributes)
  if (own !== null) return own
  const input = num(attributes, 'antiphon.usage.input_tokens')
  const output = num(attributes, 'antiphon.usage.output_tokens')
  return input !== null || output !== null ? (input ?? 0) + (output ?? 0) : null
}

/** A model call (or reviewer) that should have had a price: it names a model or is a chat or agent call. */
function isModelCall(attributes: Record<string, unknown>): boolean {
  if (attributes['antiphon.turn.cost_source'] === 'unpriced') return true
  const operation = attributes['gen_ai.operation.name']
  return (
    operation === 'chat' ||
    operation === 'invoke_agent' ||
    typeof attributes['gen_ai.request.model'] === 'string' ||
    typeof attributes['gen_ai.response.model'] === 'string'
  )
}

const EPSILON = 1e-9

/** The cost layout of a trace's spans (any export form; see {@link AxisSpan}). */
export function costLayout(spans: readonly AxisSpan[]): CostLayout {
  const ids = new Set(spans.map((span) => span.id))
  const children = new Map<string, AxisSpan[]>()
  const roots: AxisSpan[] = []
  const ordered = [...spans].sort((a, b) => a.start - b.start || a.name.localeCompare(b.name))
  for (const span of ordered) {
    if (span.parentId && span.parentId !== span.id && ids.has(span.parentId)) {
      const list = children.get(span.parentId) ?? []
      list.push(span)
      children.set(span.parentId, list)
    } else roots.push(span)
  }

  const priced = spans.some((span) => (spanUsd(span.attributes) ?? 0) > 0 || (num(span.attributes, 'antiphon.turn.cost_usd') ?? 0) > 0)
  const unit: CostLayout['unit'] = priced ? 'usd' : 'tokens'
  // the run's average USD per token, from the calls that carry both (each counted once: calls, not their roll-ups)
  let pricedUsd = 0
  let pricedTokens = 0
  for (const span of spans) {
    const usd = num(span.attributes, 'gen_ai.usage.cost')
    const tokens = callTokens(span.attributes)
    if (usd !== null && usd > 0 && tokens !== null && tokens > 0) {
      pricedUsd += usd
      pricedTokens += tokens
    }
  }
  const usdPerToken = pricedTokens > 0 ? pricedUsd / pricedTokens : null

  const own = (span: AxisSpan): { value: number; basis: CostBasis } | null => {
    const a = span.attributes
    if (unit === 'tokens') {
      const tokens = spanTokens(a)
      return tokens !== null ? { value: tokens, basis: 'tokens' } : null
    }
    const usd = spanUsd(a)
    if (usd !== null) return { value: usd, basis: 'usd' }
    const estimate = num(a, 'antiphon.turn.cost_usd')
    if (estimate !== null) return { value: estimate, basis: 'estimate' }
    const tokens = callTokens(a)
    if (tokens !== null && tokens > 0 && usdPerToken !== null) return { value: tokens * usdPerToken, basis: 'tokens' }
    return null
  }

  const values = new Map<string, { value: number | null; basis: CostBasis | null }>()
  const visiting = new Set<string>()
  const valueOf = (span: AxisSpan): number | null => {
    const known = values.get(span.id)
    if (known) return known.value
    if (visiting.has(span.id)) return null
    visiting.add(span.id)
    const mine = own(span)
    let value = mine?.value ?? null
    for (const child of children.get(span.id) ?? []) {
      const below = valueOf(child)
      if (!mine && below !== null) value = (value ?? 0) + below
    }
    values.set(span.id, { value, basis: mine?.basis ?? null })
    return value
  }
  let total = 0
  for (const root of roots) total += valueOf(root) ?? 0

  const rank = (id: string) => values.get(id)?.value ?? -1
  const position = new Map(ordered.map((span, index) => [span.id, index]))
  const compare = (a: string, b: string) => rank(b) - rank(a) || (position.get(a) ?? 0) - (position.get(b) ?? 0)

  const cells = new Map<string, CostCell>()
  const place = (span: AxisSpan, offset: number, scale: number, seen: Set<string>) => {
    if (seen.has(span.id)) return
    seen.add(span.id)
    const { value, basis } = values.get(span.id) ?? { value: null, basis: null }
    const width = value !== null && value > 0 ? value * scale : 0
    cells.set(span.id, {
      value,
      basis,
      uncosted: value !== null && value > 0 ? null : isModelCall(span.attributes) && spanUsd(span.attributes) === null ? 'unpriced' : 'no-cost',
      offsetPct: offset,
      widthPct: width,
      sharePct: value !== null && total > 0 ? (value * 100) / total : null,
      tokens: spanTokens(span.attributes),
    })
    const kids = [...(children.get(span.id) ?? [])].sort((x, y) => compare(x.id, y.id))
    const sum = kids.reduce((acc, kid) => acc + Math.max(0, values.get(kid.id)?.value ?? 0), 0)
    // children whose own measures add up to more than the parent's (estimates under an actual cost) are scaled to fit it
    const childScale = sum > (value ?? 0) + EPSILON && sum > 0 ? width / sum : scale
    let cursor = offset
    for (const kid of kids) {
      place(kid, cursor, childScale, seen)
      cursor += cells.get(kid.id)?.widthPct ?? 0
    }
  }
  const seen = new Set<string>()
  let cursor = 0
  const scale = total > 0 ? 100 / total : 0
  for (const root of [...roots].sort((x, y) => compare(x.id, y.id))) {
    place(root, cursor, scale, seen)
    cursor += cells.get(root.id)?.widthPct ?? 0
  }

  return { unit, total, usdPerToken, cells, compare }
}

/** What an uncosted span's marker reads, and its hover text. */
export function uncostedLabel(reason: Uncosted, attributes: Record<string, unknown>): { text: string; title: string } {
  if (reason === 'unpriced') return { text: 'no price', title: 'A model call with no price and no tokens to estimate by' }
  const kind = attributes['antiphon.node.kind']
  const what = attributes['antiphon.cache.status'] === 'hit' ? 'a cache hit' : typeof kind === 'string' ? `a ${kind} step` : 'a step without a model call'
  return { text: 'no cost', title: `No model cost: ${what}` }
}

/** "≈ by tokens" for a span sized by its tokens, "~ price table" for a turn estimate; null for an actual cost. */
export function costBasisNote(cell: CostCell, layout: CostLayout): { text: string; title: string } | null {
  if (layout.unit === 'tokens' || cell.basis === null || cell.basis === 'usd') return null
  if (cell.basis === 'estimate') return { text: '~ price table', title: 'Estimated from the price table (antiphon.turn.cost_usd)' }
  const rate = layout.usdPerToken !== null ? ` at the run's average $${(layout.usdPerToken * 1_000_000).toFixed(2)} per million tokens` : ''
  return { text: '≈ by tokens', title: `Estimated by tokens: ${cell.tokens ?? 0} tokens${rate}; this model has no price` }
}

// ------------------------------------------------------------------ roll-up

export type CostRollUpEntry = {
  name: string
  /** Summed USD; null when nothing in it is priced. */
  usd: number | null
  /** Share of the run's USD, percent; null without USD. */
  sharePct: number | null
  tokens: number | null
  /** Model calls (spans that carry their own usage), each counted once. */
  calls: number
  /** Node executions summed (one per round for a node that ran each round). */
  executions: number
}

export type CostRollUpScope = {
  usd: number | null
  tokens: number | null
  calls: number
  byNode: CostRollUpEntry[]
  byReviewer: CostRollUpEntry[]
}

export type CostRollUp = CostRollUpScope & {
  /** The run root's own cost (`antiphon.cost_usd`), to check the roll-up against. */
  rootUsd: number | null
  rounds: (CostRollUpScope & { round: number; sharePct: number | null })[]
}

/** The calls under (and including) a span, not looking below a call: a reviewer's cost already covers its turns. */
function callsUnder(span: AxisSpan, children: Map<string, AxisSpan[]>): { calls: number; tokens: number | null } {
  let calls = 0
  let tokens: number | null = null
  const stack = [span]
  const seen = new Set<string>()
  while (stack.length) {
    const at = stack.pop()!
    if (seen.has(at.id)) continue
    seen.add(at.id)
    const a = at.attributes
    if (num(a, 'gen_ai.usage.cost') !== null || callTokens(a) !== null) {
      calls++
      const own = callTokens(a)
      if (own !== null) tokens = (tokens ?? 0) + own
      continue
    }
    stack.push(...(children.get(at.id) ?? []))
  }
  return { calls, tokens }
}

/** A node execution's USD: its own or rolled-up cost, else the sum of its children's. */
function usdUnder(span: AxisSpan, children: Map<string, AxisSpan[]>, seen = new Set<string>()): number | null {
  if (seen.has(span.id)) return null
  seen.add(span.id)
  const own = spanUsd(span.attributes)
  if (own !== null) return own
  let sum: number | null = null
  for (const child of children.get(span.id) ?? []) {
    const below = usdUnder(child, children, seen)
    if (below !== null) sum = (sum ?? 0) + below
  }
  return sum
}

type Row = { name: string; round: number | null; usd: number | null; tokens: number | null; calls: number }

function group(rows: Row[], total: number | null): CostRollUpEntry[] {
  const entries = new Map<string, CostRollUpEntry>()
  for (const row of rows) {
    const entry = entries.get(row.name) ?? { name: row.name, usd: null, sharePct: null, tokens: null, calls: 0, executions: 0 }
    if (row.usd !== null) entry.usd = (entry.usd ?? 0) + row.usd
    if (row.tokens !== null) entry.tokens = (entry.tokens ?? 0) + row.tokens
    entry.calls += row.calls
    entry.executions++
    entries.set(row.name, entry)
  }
  for (const entry of entries.values()) entry.sharePct = entry.usd !== null && total !== null && total > 0 ? (entry.usd * 100) / total : null
  return [...entries.values()].sort((a, b) => (b.usd ?? -1) - (a.usd ?? -1) || (b.tokens ?? -1) - (a.tokens ?? -1) || a.name.localeCompare(b.name))
}

function scope(nodes: Row[], reviewers: Row[], total: number | null): CostRollUpScope {
  const sum = (values: (number | null)[]) => (values.some((v) => v !== null) ? values.reduce<number>((acc, v) => acc + (v ?? 0), 0) : null)
  return {
    usd: sum(nodes.map((n) => n.usd)),
    tokens: sum(nodes.map((n) => n.tokens)),
    calls: nodes.reduce((acc, n) => acc + n.calls, 0),
    byNode: group(nodes, total),
    byReviewer: group(reviewers, total),
  }
}

/**
 * The run's cost per node name and per reviewer, summed across rounds, and the same split per round. Node costs are taken
 * from the top-level node executions only (a reviewer's execution sits inside its fan-out node, whose roll-up already
 * holds it), so the node costs add up to the root's cost with nothing counted twice; reviewers are listed on their own.
 */
export function costRollUp(spans: readonly AxisSpan[]): CostRollUp {
  const byId = new Map(spans.map((span) => [span.id, span]))
  const children = new Map<string, AxisSpan[]>()
  for (const span of spans) {
    if (!span.parentId || span.parentId === span.id || !byId.has(span.parentId)) continue
    const list = children.get(span.parentId) ?? []
    list.push(span)
    children.set(span.parentId, list)
  }
  const isNode = (span: AxisSpan) => typeof span.attributes['antiphon.node.kind'] === 'string'
  const insideNode = (span: AxisSpan) => {
    const seen = new Set([span.id])
    for (let parent = span.parentId ? byId.get(span.parentId) : undefined; parent && !seen.has(parent.id); parent = parent.parentId ? byId.get(parent.parentId) : undefined) {
      if (isNode(parent)) return true
      seen.add(parent.id)
    }
    return false
  }
  const rowOf = (span: AxisSpan, name: string): Row => {
    const { calls, tokens } = callsUnder(span, children)
    return { name, round: num(span.attributes, 'antiphon.iteration'), usd: usdUnder(span, children), tokens, calls }
  }

  const nodes: Row[] = []
  const reviewers: Row[] = []
  for (const span of spans) {
    if (!isNode(span)) continue
    const a = span.attributes
    if (!insideNode(span)) nodes.push(rowOf(span, typeof a['antiphon.node.id'] === 'string' ? a['antiphon.node.id'] : span.name))
    const item = a['antiphon.node.item']
    if (a['antiphon.node.kind'] === 'Agent' && typeof item === 'string' && item)
      reviewers.push(rowOf(span, typeof a['gen_ai.agent.name'] === 'string' && a['gen_ai.agent.name'] ? a['gen_ai.agent.name'] : item))
  }

  const root = spans.find((span) => !span.parentId || !byId.has(span.parentId))
  const rootUsd = root ? spanUsd(root.attributes) : null
  const all = scope(nodes, reviewers, null)
  const total = rootUsd ?? all.usd
  const overall = scope(nodes, reviewers, total)
  const roundNumbers = [...new Set(nodes.map((n) => n.round).filter((r): r is number => r !== null))].sort((a, b) => a - b)
  const rounds = roundNumbers.map((round) => {
    const split = scope(
      nodes.filter((n) => n.round === round),
      reviewers.filter((r) => r.round === round),
      total,
    )
    return { ...split, round, sharePct: split.usd !== null && total !== null && total > 0 ? (split.usd * 100) / total : null }
  })
  return { ...overall, rootUsd, rounds }
}
