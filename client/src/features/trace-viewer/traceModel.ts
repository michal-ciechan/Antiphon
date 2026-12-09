/**
 * GitHub #147: an Antiphon transcript trace (OTLP/JSON, OTel GenAI spans with OpenInference content keys; contract in
 * docs/features/012-review-engine/api.md, "Transcript traces") as the span tree the trace viewer draws.
 *
 * The OTLP-to-span-tree conversion is AgentPrism's (`@evilmartians/agent-prism-data`, MIT). This module adds what the
 * Antiphon export carries beyond it: span events (prompts, thinking, turn ends, compaction, truncation), the error
 * roll-up attributes, the content markers, the usage the server moved to `antiphon.usage.*` so it is counted once, and
 * the root summary (model, tokens, cost, duration, exit code).
 *
 * Portions (the tree search, `filterTranscriptSpans`) are adapted from AgentPrism
 * (https://github.com/evilmartians/agent-prism), Copyright 2025 Evil Martians, Yuri Mikhin, Ivan Eltsov, Gleb Stroganov,
 * Kirill Yakovenko, under the MIT License; see ./LICENSE.
 */
import { openTelemetrySpanAdapter } from '@evilmartians/agent-prism-data'
import type {
  OpenTelemetryAnyValue,
  OpenTelemetryAttribute,
  OpenTelemetryDocument,
  OpenTelemetrySpan,
  TraceReasoning,
  TraceSpan,
} from '@evilmartians/agent-prism-types'
import type { AxisSpan } from './traceAxis'

export type { OpenTelemetryDocument } from '@evilmartians/agent-prism-types'

export type TraceAttrValue = string | number | boolean | string[] | null

export type TranscriptEvent = {
  name: string
  /** Milliseconds since the epoch; 0 when the event carried no time. */
  time: number
  attributes: Record<string, TraceAttrValue>
}

/** What the viewer draws a span as: from `gen_ai.operation.name`, else the span name. */
export type TranscriptSpanKind = 'agent' | 'chat' | 'tool' | 'other'

export type TranscriptSpanMeta = {
  /** The OTLP span name (`chat {model}`, `execute_tool {tool}`, `invoke_agent {agent}`). */
  name: string
  operation: string | null
  kind: TranscriptSpanKind
  attributes: Record<string, TraceAttrValue>
  events: TranscriptEvent[]
  depth: number
  model: string | null
  toolName: string | null
  /** The span's own tokens, or (for a parent) the `antiphon.usage.*` the server kept after moving usage to the calls. */
  inputTokens: number | null
  outputTokens: number | null
  cacheReadTokens: number | null
  cacheCreationTokens: number | null
  /** The span's own cost (`gen_ai.usage.cost`), else the server's roll-up of the spans below it (`antiphon.cost_usd`). */
  costUsd: number | null
  /** GitHub #166: a transcript turn's estimate from the price table (`antiphon.turn.cost_usd`); null when it has none. */
  turnCostUsd: number | null
  /** GitHub #166: `price-table`, or `unpriced` when no price row priced the turn (`antiphon.turn.cost_source`). */
  turnCostSource: string | null
  /** GitHub #166: the price row a turn was priced by, `provider:model` (`antiphon.turn.price`). */
  turnPrice: string | null
  /** GitHub #166: 1 for the costliest turn of the trace, 2 for the next, ... (top {@link COSTLIEST_TURNS} only). */
  costRank: number | null
  /** GitHub #166 / #136: the span was answered from the model cache (`antiphon.cache.status: hit`). */
  cacheHit: boolean
  cacheSavedUsd: number | null
  /** The run the cached answer was made in, when the viewer may read it (`antiphon.cache.origin.run_id`). */
  cacheOriginRunId: string | null
  thinkingText: string | null
  thinkingChars: number | null
  /** A unified diff (`antiphon.tool.diff`, content only). */
  diff: string | null
  diffHunks: number | null
  isError: boolean
  errorType: string | null
  statusMessage: string | null
  /** ERROR spans below this one (`antiphon.descendant_errors`, else counted here). */
  descendantErrors: number
  /** Failed tool calls below this one, on the root and agent spans (`antiphon.tool_errors`, else counted here). */
  toolErrors: number
  compactions: TranscriptEvent[]
  /** A content value on this span was cut (`antiphon.content.truncated`). */
  contentTruncated: boolean
  /** This span's content was dropped by the trace's content budget (`antiphon.content.omitted`). */
  contentOmitted: boolean
  /** Spans the server dropped from this trace (`antiphon.trace.spans_omitted`, root only). */
  spansOmitted: number | null
  /** Spans whose content the budget dropped (`antiphon.content.spans_omitted`, root only). */
  contentSpansOmitted: number | null
  /** An `antiphon.trace.truncated` event is on this span. */
  traceTruncated: boolean
  /** The retained transcript was cut at capture (`antiphon.transcript.truncated`). */
  transcriptTruncated: boolean
  /** An `invoke_agent` span below the root: a sub-agent (or, in a run trace, a reviewer). */
  subagent: boolean
  inProgress: boolean
  attempt: number | null
  exitCode: number | null
  /** The tool call has no recorded result (`antiphon.tool.result: unrecorded`). */
  resultUnrecorded: boolean
}

export type TranscriptSpan = Omit<TraceSpan, 'children' | 'metadata'> & {
  metadata: TranscriptSpanMeta
  children: TranscriptSpan[]
}

export type TraceSummary = {
  title: string
  /** The costliest model (GitHub #166: the run root's `antiphon.models[0]`), else the root's or a call's model. */
  model: string | null
  /** GitHub #166: every model the run used, the costliest first (the root's `antiphon.models`); empty when not listed. */
  models: string[]
  inputTokens: number | null
  outputTokens: number | null
  costUsd: number | null
  durationMs: number
  exitCode: number | null
  callStatus: string | null
  spanCount: number
  errors: number
  toolErrors: number
  compactions: number
  spansOmitted: number | null
  contentSpansOmitted: number | null
  truncatedValues: number
  transcriptTruncated: boolean
  inProgress: boolean
}

export type TranscriptTrace = {
  roots: TranscriptSpan[]
  /** Every span, parents before children. */
  spans: TranscriptSpan[]
  byId: Map<string, TranscriptSpan>
  summary: TraceSummary
}

// ------------------------------------------------------------------ attribute reading

function anyValue(value: OpenTelemetryAnyValue | null | undefined): TraceAttrValue {
  if (!value) return null
  if (value.stringValue != null) return value.stringValue
  if (value.boolValue != null) return value.boolValue
  if (value.intValue != null) {
    const number = Number(value.intValue)
    return Number.isFinite(number) ? number : String(value.intValue)
  }
  if (value.doubleValue != null) {
    const number = Number(value.doubleValue)
    return Number.isFinite(number) ? number : String(value.doubleValue)
  }
  if (value.arrayValue) {
    return (value.arrayValue.values ?? []).map((item) => {
      const plain = anyValue(item)
      return plain === null ? '' : String(plain)
    })
  }
  if (value.kvlistValue) return JSON.stringify(Object.fromEntries((value.kvlistValue.values ?? []).map((kv) => [kv.key ?? '', anyValue(kv.value)])))
  if (value.bytesValue != null) return value.bytesValue
  return null
}

/** OTLP attributes as a flat record (the JSONL form's shape). */
export function flatAttributes(attributes: readonly OpenTelemetryAttribute[] | null | undefined): Record<string, TraceAttrValue> {
  const out: Record<string, TraceAttrValue> = {}
  for (const attribute of attributes ?? []) {
    if (attribute.key) out[attribute.key] = anyValue(attribute.value)
  }
  return out
}

function nanosToMs(nanos: string | number | null | undefined): number {
  if (nanos === null || nanos === undefined || nanos === '') return 0
  try {
    return Number(BigInt(nanos) / 1_000_000n)
  } catch {
    const number = Number(nanos)
    return Number.isFinite(number) ? Math.floor(number / 1_000_000) : 0
  }
}

const str = (attrs: Record<string, TraceAttrValue>, key: string): string | null => {
  const value = attrs[key]
  return typeof value === 'string' && value !== '' ? value : null
}

const num = (attrs: Record<string, TraceAttrValue>, key: string): number | null => {
  const value = attrs[key]
  if (typeof value === 'number' && Number.isFinite(value)) return value
  if (typeof value === 'string' && value.trim() !== '' && Number.isFinite(Number(value))) return Number(value)
  return null
}

const bool = (attrs: Record<string, TraceAttrValue>, key: string): boolean => attrs[key] === true || attrs[key] === 'true'

const firstNum = (attrs: Record<string, TraceAttrValue>, ...keys: string[]): number | null => {
  for (const key of keys) {
    const value = num(attrs, key)
    if (value !== null) return value
  }
  return null
}

function operationOf(name: string, attrs: Record<string, TraceAttrValue>): string | null {
  const operation = str(attrs, 'gen_ai.operation.name')
  if (operation) return operation
  const first = name.split(' ')[0]
  return first === 'chat' || first === 'execute_tool' || first === 'invoke_agent' ? first : null
}

function kindOf(operation: string | null, attrs: Record<string, TraceAttrValue>): TranscriptSpanKind {
  if (operation === 'invoke_agent' || operation === 'create_agent') return 'agent'
  if (operation === 'chat' || operation === 'text_completion' || operation === 'generate_content') return 'chat'
  if (operation === 'execute_tool') return 'tool'
  const openInference = str(attrs, 'openinference.span.kind')
  if (openInference === 'AGENT') return 'agent'
  if (openInference === 'LLM') return 'chat'
  if (openInference === 'TOOL') return 'tool'
  return 'other'
}

function isStatusError(span: OpenTelemetrySpan): boolean {
  const code = span.status?.code
  return code === 2 || code === 'STATUS_CODE_ERROR'
}

// ------------------------------------------------------------------ the tree

function collectSpans(document: OpenTelemetryDocument): OpenTelemetrySpan[] {
  const spans: OpenTelemetrySpan[] = []
  for (const resource of document.resourceSpans ?? []) {
    for (const scope of resource.scopeSpans ?? []) spans.push(...(scope.spans ?? []))
  }
  return spans
}

function emptySummary(): TraceSummary {
  return {
    title: '',
    model: null,
    models: [],
    inputTokens: null,
    outputTokens: null,
    costUsd: null,
    durationMs: 0,
    exitCode: null,
    callStatus: null,
    spanCount: 0,
    errors: 0,
    toolErrors: 0,
    compactions: 0,
    spansOmitted: null,
    contentSpansOmitted: null,
    truncatedValues: 0,
    transcriptTruncated: false,
    inProgress: false,
  }
}

/**
 * Builds the viewer's span tree from an OTLP/JSON export. A span whose parent is not in the export becomes a root
 * (AgentPrism's tree builder would drop it), so a partial export never loses spans.
 */
export function buildTranscriptTrace(document: OpenTelemetryDocument | null | undefined): TranscriptTrace {
  const raw = document ? collectSpans(document) : []
  const ids = new Set(raw.map((span) => span.spanId))
  const rawById = new Map<string, OpenTelemetrySpan>()
  const rooted = raw.map((span) => {
    rawById.set(span.spanId, span)
    return span.parentSpanId && ids.has(span.parentSpanId) && span.parentSpanId !== span.spanId ? span : { ...span, parentSpanId: null }
  })
  const tree = openTelemetrySpanAdapter.convertRawSpansToSpanTree(rooted)

  const spans: TranscriptSpan[] = []
  const byId = new Map<string, TranscriptSpan>()
  const toTranscript = (span: TraceSpan, depth: number, rootLevel: boolean): TranscriptSpan => {
    const source = rawById.get(span.id)
    const name = source?.name ?? span.title
    const attrs = flatAttributes(source?.attributes)
    const operation = operationOf(name, attrs)
    const kind = kindOf(operation, attrs)
    const events: TranscriptEvent[] = (source?.events ?? []).map((event) => ({
      name: event.name ?? '',
      time: nanosToMs(event.timeUnixNano),
      attributes: flatAttributes(event.attributes),
    }))
    const thinkingText = str(attrs, 'antiphon.thinking.text')
    const thinkingChars = num(attrs, 'antiphon.thinking.chars')
      ?? (events.some((event) => event.name === 'antiphon.thinking')
        ? events.filter((event) => event.name === 'antiphon.thinking').reduce((sum, event) => sum + (num(event.attributes, 'antiphon.thinking.chars') ?? 0), 0)
        : null)
    const reasoning: TraceReasoning | undefined = thinkingText
      ? { content: thinkingText, tokens: span.reasoning?.tokens ?? num(attrs, 'antiphon.usage.reasoning_tokens') ?? undefined }
      : span.reasoning ?? ((thinkingChars ?? 0) > 0 || (num(attrs, 'antiphon.usage.reasoning_tokens') ?? 0) > 0
        ? { content: '', tokens: num(attrs, 'antiphon.usage.reasoning_tokens') ?? undefined }
        : undefined)
    const isError = source ? isStatusError(source) : span.status === 'error'
    const meta: TranscriptSpanMeta = {
      name,
      operation,
      kind,
      attributes: attrs,
      events,
      depth,
      model: str(attrs, 'gen_ai.response.model') ?? str(attrs, 'gen_ai.request.model') ?? str(attrs, 'llm.model_name'),
      toolName: str(attrs, 'gen_ai.tool.name') ?? str(attrs, 'tool.name'),
      inputTokens: firstNum(attrs, 'gen_ai.usage.input_tokens', 'antiphon.usage.input_tokens'),
      outputTokens: firstNum(attrs, 'gen_ai.usage.output_tokens', 'antiphon.usage.output_tokens'),
      cacheReadTokens: num(attrs, 'gen_ai.usage.cache_read.input_tokens'),
      cacheCreationTokens: num(attrs, 'gen_ai.usage.cache_creation.input_tokens'),
      costUsd: firstNum(attrs, 'gen_ai.usage.cost', 'antiphon.cost_usd'),
      turnCostUsd: num(attrs, 'antiphon.turn.cost_usd'),
      turnCostSource: str(attrs, 'antiphon.turn.cost_source'),
      turnPrice: str(attrs, 'antiphon.turn.price'),
      costRank: null,
      cacheHit: str(attrs, 'antiphon.cache.status') === 'hit',
      cacheSavedUsd: num(attrs, 'antiphon.cache.saved_usd'),
      cacheOriginRunId: str(attrs, 'antiphon.cache.origin.run_id'),
      thinkingText,
      thinkingChars,
      diff: str(attrs, 'antiphon.tool.diff'),
      diffHunks: num(attrs, 'antiphon.tool.diff.hunks'),
      isError,
      errorType: str(attrs, 'error.type'),
      statusMessage: source?.status?.message ?? null,
      descendantErrors: 0,
      toolErrors: 0,
      compactions: events.filter((event) => event.name === 'antiphon.compaction' || event.name === 'antiphon.compaction.summary'),
      contentTruncated: bool(attrs, 'antiphon.content.truncated'),
      contentOmitted: bool(attrs, 'antiphon.content.omitted'),
      spansOmitted: num(attrs, 'antiphon.trace.spans_omitted'),
      contentSpansOmitted: num(attrs, 'antiphon.content.spans_omitted'),
      traceTruncated: events.some((event) => event.name === 'antiphon.trace.truncated'),
      transcriptTruncated: bool(attrs, 'antiphon.transcript.truncated'),
      subagent: kind === 'agent' && !rootLevel,
      inProgress: bool(attrs, 'antiphon.in_progress'),
      attempt: num(attrs, 'antiphon.attempt'),
      exitCode: num(attrs, 'antiphon.exit_code'),
      resultUnrecorded: str(attrs, 'antiphon.tool.result') === 'unrecorded',
    }
    const node: TranscriptSpan = {
      ...span,
      title: name,
      reasoning,
      status: isError ? 'error' : meta.inProgress ? 'pending' : span.status,
      metadata: meta,
      children: [],
    }
    spans.push(node)
    byId.set(node.id, node)
    node.children = (span.children ?? []).map((child) => toTranscript(child, depth + 1, false))
    return node
  }
  const roots = tree.map((span) => toTranscript(span, 0, true))

  // Error roll-up: the server's counts when present, else counted here (a hand-built or older export).
  const rollUp = (node: TranscriptSpan): { errors: number; toolErrors: number } => {
    let errors = 0
    let toolErrors = 0
    for (const child of node.children) {
      const below = rollUp(child)
      errors += below.errors + (child.metadata.isError ? 1 : 0)
      toolErrors += below.toolErrors + (child.metadata.isError && child.metadata.kind === 'tool' ? 1 : 0)
    }
    const attrs = node.metadata.attributes
    node.metadata.descendantErrors = num(attrs, 'antiphon.descendant_errors') ?? errors
    const toolRollUp = node.metadata.depth === 0 || node.metadata.kind === 'agent'
    node.metadata.toolErrors = num(attrs, 'antiphon.tool_errors') ?? (toolRollUp ? toolErrors : 0)
    return { errors, toolErrors }
  }
  roots.forEach(rollUp)
  rankTurnCosts(spans)

  return { roots, spans, byId, summary: summarize(roots, spans) }
}

/** GitHub #166: how many of the costliest turns are marked. */
export const COSTLIEST_TURNS = 5

/** A turn's cost: its own, else its price-table estimate; null when it has neither. */
export function turnCost(meta: Pick<TranscriptSpanMeta, 'costUsd' | 'turnCostUsd'>): number | null {
  return meta.costUsd ?? meta.turnCostUsd
}

/** GitHub #166: marks the {@link COSTLIEST_TURNS} costliest chat spans (own cost or estimate, above zero) 1, 2, ... */
function rankTurnCosts(spans: TranscriptSpan[]) {
  const priced = spans
    .filter((span) => span.metadata.kind === 'chat' && (turnCost(span.metadata) ?? 0) > 0)
    .sort((a, b) => (turnCost(b.metadata) ?? 0) - (turnCost(a.metadata) ?? 0))
  priced.slice(0, COSTLIEST_TURNS).forEach((span, index) => {
    span.metadata.costRank = index + 1
  })
}

function summarize(roots: TranscriptSpan[], spans: TranscriptSpan[]): TraceSummary {
  const summary = emptySummary()
  const root = roots[0]
  summary.spanCount = spans.length
  if (!root) return summary
  const chats = spans.filter((span) => span.metadata.kind === 'chat')
  const attempts = spans.filter((span) => span.metadata.attempt !== null).sort((a, b) => (a.metadata.attempt ?? 0) - (b.metadata.attempt ?? 0))
  const latest = attempts[attempts.length - 1]
  const sum = (values: (number | null)[]) => (values.some((value) => value !== null) ? values.reduce<number>((total, value) => total + (value ?? 0), 0) : null)

  summary.title = root.metadata.name
  // GitHub #166: a run root lists its models, costliest first, the same with sessions on or off; else the root's own model.
  const models = root.metadata.attributes['antiphon.models']
  summary.models = Array.isArray(models) ? models.filter((model) => model !== '') : []
  summary.model = summary.models[0] ?? root.metadata.model ?? latest?.metadata.model ?? chats.find((chat) => chat.metadata.model)?.metadata.model ?? null
  summary.inputTokens = root.metadata.inputTokens ?? sum(attempts.map((attempt) => attempt.metadata.inputTokens)) ?? sum(chats.map((chat) => chat.metadata.inputTokens))
  summary.outputTokens = root.metadata.outputTokens ?? sum(attempts.map((attempt) => attempt.metadata.outputTokens)) ?? sum(chats.map((chat) => chat.metadata.outputTokens))
  summary.costUsd = root.metadata.costUsd ?? sum(attempts.map((attempt) => attempt.metadata.costUsd)) ?? sum(chats.map((chat) => chat.metadata.costUsd))
  summary.durationMs = Math.max(0, +root.endTime - +root.startTime)
  summary.exitCode = root.metadata.exitCode ?? latest?.metadata.exitCode ?? null
  summary.callStatus = str(root.metadata.attributes, 'antiphon.call.status') ?? (latest ? str(latest.metadata.attributes, 'antiphon.call.status') : null)
  summary.errors = roots.reduce((total, span) => total + span.metadata.descendantErrors + (span.metadata.isError ? 1 : 0), 0)
  summary.toolErrors = roots.reduce((total, span) => total + span.metadata.toolErrors, 0)
  summary.compactions = spans.reduce((total, span) => total + span.metadata.compactions.filter((event) => event.name === 'antiphon.compaction').length, 0)
  summary.spansOmitted = root.metadata.spansOmitted
  summary.contentSpansOmitted = root.metadata.contentSpansOmitted
  summary.truncatedValues = spans.filter((span) => span.metadata.contentTruncated).length
  summary.transcriptTruncated = spans.some((span) => span.metadata.transcriptTruncated)
  summary.inProgress = root.metadata.inProgress
  return summary
}

// ------------------------------------------------------------------ axis spans (GitHub #215 / #216)

/** The viewer's spans in the axis and cost layouts' form, each with its parent's id. */
export function transcriptAxisSpans(spans: readonly TranscriptSpan[]): AxisSpan[] {
  const parents = new Map<string, string>()
  for (const span of spans) for (const child of span.children) parents.set(child.id, span.id)
  return spans.map((span) => ({
    id: span.id,
    parentId: parents.get(span.id) ?? null,
    name: span.metadata.name,
    start: +span.startTime,
    end: +span.endTime,
    attributes: span.metadata.attributes,
  }))
}

/** An OTLP/JSON export's spans in the axis and cost layouts' form, without building the span tree. */
export function otlpAxisSpans(document: OpenTelemetryDocument | null | undefined): AxisSpan[] {
  return (document ? collectSpans(document) : []).map((span) => ({
    id: span.spanId,
    parentId: span.parentSpanId && span.parentSpanId !== span.spanId ? span.parentSpanId : null,
    name: span.name ?? '',
    start: nanosToMs(span.startTimeUnixNano),
    end: nanosToMs(span.endTimeUnixNano),
    attributes: flatAttributes(span.attributes),
  }))
}

// ------------------------------------------------------------------ rows, search

export type TraceRow = {
  span: TranscriptSpan
  depth: number
  hasChildren: boolean
  expanded: boolean
}

/** The rows a tree with `expanded` open shows, in order: what the virtualised list windows over. */
export function visibleRows(roots: readonly TranscriptSpan[], expanded: ReadonlySet<string>): TraceRow[] {
  const rows: TraceRow[] = []
  const stack: { span: TranscriptSpan; depth: number }[] = []
  for (let i = roots.length - 1; i >= 0; i--) stack.push({ span: roots[i], depth: 0 })
  while (stack.length) {
    const { span, depth } = stack.pop()!
    const open = expanded.has(span.id)
    rows.push({ span, depth, hasChildren: span.children.length > 0, expanded: open })
    if (open) for (let i = span.children.length - 1; i >= 0; i--) stack.push({ span: span.children[i], depth: depth + 1 })
  }
  return rows
}

/** Every span id that has children: "expand all". */
export function expandableIds(roots: readonly TranscriptSpan[]): string[] {
  const ids: string[] = []
  const stack = [...roots]
  while (stack.length) {
    const span = stack.pop()!
    if (span.children.length > 0) {
      ids.push(span.id)
      stack.push(...span.children)
    }
  }
  return ids
}

function matches(span: TranscriptSpan, needle: string): boolean {
  return span.title.toLowerCase().includes(needle)
    || (span.metadata.toolName?.toLowerCase().includes(needle) ?? false)
    || (span.metadata.model?.toLowerCase().includes(needle) ?? false)
}

/**
 * Keeps the spans whose name, tool or model contains `search` (case-insensitive) and their ancestors, preserving the
 * nesting (AgentPrism's `filterSpansRecursively`, also matching tool and model).
 */
export function filterTranscriptSpans(spans: readonly TranscriptSpan[], search: string): TranscriptSpan[] {
  const needle = search.trim().toLowerCase()
  if (!needle) return [...spans]
  return spans.flatMap((span) => {
    const children = filterTranscriptSpans(span.children, needle)
    return matches(span, needle) || children.length > 0 ? [{ ...span, children }] : []
  })
}

/** GitHub #216: the tree with every span's children reordered by `compare` (the cost layout's costliest first). */
export function sortTranscriptSpans(spans: readonly TranscriptSpan[], compare: (a: TranscriptSpan, b: TranscriptSpan) => number): TranscriptSpan[] {
  return [...spans].sort(compare).map((span) => (span.children.length ? { ...span, children: sortTranscriptSpans(span.children, compare) } : span))
}

/** Keeps the failed spans and their ancestors ("errors only"). */
export function filterErrorSpans(spans: readonly TranscriptSpan[]): TranscriptSpan[] {
  return spans.flatMap((span) => {
    const children = filterErrorSpans(span.children)
    return span.metadata.isError || children.length > 0 ? [{ ...span, children }] : []
  })
}
