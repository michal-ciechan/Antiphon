/**
 * GitHub #147: builders for synthetic OTLP/JSON transcript traces, in the shape the server exports (contract:
 * docs/features/012-review-engine/api.md, "Transcript traces"). Used by the tests, Storybook and the in-memory review
 * API, which keeps no transcripts of its own.
 */
import type { OpenTelemetryAnyValue, OpenTelemetryAttribute, OpenTelemetryDocument, OpenTelemetrySpan } from '@evilmartians/agent-prism-types'

export type FixtureAttr = string | number | boolean | string[]

export type FixtureSpan = {
  id: string
  parent?: string | null
  name: string
  /** Milliseconds from the trace start. */
  start?: number
  end?: number
  attrs?: Record<string, FixtureAttr>
  events?: { name: string; at?: number; attrs?: Record<string, FixtureAttr> }[]
  error?: boolean
  kind?: 1 | 3
}

const BASE_MS = Date.UTC(2026, 11, 4, 12, 0, 0)

function value(raw: FixtureAttr): OpenTelemetryAnyValue {
  if (Array.isArray(raw)) return { arrayValue: { values: raw.map((item) => ({ stringValue: item })) } }
  if (typeof raw === 'boolean') return { boolValue: raw }
  if (typeof raw === 'number') return Number.isInteger(raw) ? { intValue: String(raw) } : { doubleValue: raw }
  return { stringValue: raw }
}

function attributes(attrs: Record<string, FixtureAttr> | undefined): OpenTelemetryAttribute[] {
  return Object.entries(attrs ?? {}).map(([key, raw]) => ({ key, value: value(raw) }))
}

const nanos = (ms: number) => `${BigInt(BASE_MS + ms) * 1_000_000n}`

/** A 16-hex span id from any label, so fixtures can name spans. */
export function fixtureSpanId(label: string): string {
  let hash = 0n
  for (const char of label) hash = (hash * 131n + BigInt(char.codePointAt(0) ?? 0)) % 0xffffffffffffffffn
  return hash.toString(16).padStart(16, '0')
}

export function otlpSpan(span: FixtureSpan, traceId = '0'.repeat(31) + '1'): OpenTelemetrySpan {
  const start = span.start ?? 0
  return {
    traceId,
    spanId: fixtureSpanId(span.id),
    parentSpanId: span.parent ? fixtureSpanId(span.parent) : undefined,
    name: span.name,
    kind: span.kind ?? 1,
    startTimeUnixNano: nanos(start),
    endTimeUnixNano: nanos(span.end ?? start + 100),
    attributes: attributes(span.attrs),
    events: (span.events ?? []).map((event) => ({ name: event.name, timeUnixNano: nanos(event.at ?? start), attributes: attributes(event.attrs) })),
    status: { code: span.error ? 2 : 0 },
  }
}

export function otlpDocument(spans: FixtureSpan[]): OpenTelemetryDocument {
  return {
    resourceSpans: [
      {
        resource: { attributes: [{ key: 'service.name', value: { stringValue: 'antiphon-review' } }] },
        scopeSpans: [{ scope: { name: 'Antiphon.Review.TraceExport' }, spans: spans.map((span) => otlpSpan(span)) }],
      },
    ],
  }
}

/**
 * A one-shot reviewer execution: the execution span, one `claude -p` attempt, a chat call with thinking and a
 * compaction, a Task tool that started a sub-agent whose Bash call failed, and a chat call whose answer was cut.
 * With `content`, the spans carry `input.value`/`output.value`/`antiphon.thinking.text`/`antiphon.tool.diff`.
 */
export function oneShotReviewerSpans(content = false, executionLabel = 'execution'): FixtureSpan[] {
  const root = executionLabel
  const text = (values: Record<string, FixtureAttr>) => (content ? values : {})
  return [
    {
      id: root,
      name: 'invoke_agent security',
      start: 0,
      end: 9000,
      attrs: { 'gen_ai.operation.name': 'invoke_agent', 'openinference.span.kind': 'AGENT', 'antiphon.cost_usd': 0.1234 },
    },
    {
      id: `${root}/attempt-1`,
      parent: root,
      name: 'invoke_agent claude-cli',
      start: 100,
      end: 8900,
      attrs: {
        'gen_ai.operation.name': 'invoke_agent',
        'openinference.span.kind': 'AGENT',
        'gen_ai.request.model': 'claude-opus-4-1',
        'antiphon.attempt': 1,
        'antiphon.exit_code': 0,
        'antiphon.call.status': 'completed',
        'antiphon.usage.input_tokens': 1500,
        'antiphon.usage.output_tokens': 320,
        'antiphon.transcript.format': 'claude-stream-json',
        ...text({ 'input.value': 'Review the security of this change.', 'output.value': '{"findings":[]}', 'output.mime_type': 'application/json' }),
      },
    },
    {
      id: `${root}/chat-1`,
      parent: `${root}/attempt-1`,
      name: 'chat claude-opus-4-1',
      start: 200,
      end: 2000,
      kind: 3,
      attrs: {
        'gen_ai.operation.name': 'chat',
        'openinference.span.kind': 'LLM',
        'gen_ai.request.model': 'claude-opus-4-1',
        'gen_ai.usage.input_tokens': 1000,
        'gen_ai.usage.output_tokens': 200,
        'antiphon.thinking.chars': 42,
        ...text({ 'input.value': 'Review the security of this change.', 'output.value': 'Let me look at the diff.', 'antiphon.thinking.text': 'The change touches auth.' }),
      },
      events: [
        { name: 'antiphon.user_prompt', at: 200, attrs: { 'antiphon.prompt.chars': 35 } },
        { name: 'antiphon.compaction', at: 1500, attrs: { 'antiphon.compaction.trigger': 'auto', 'antiphon.compaction.tokens_before': 150000 } },
      ],
    },
    {
      id: `${root}/tool-task`,
      parent: `${root}/attempt-1`,
      name: 'execute_tool Task',
      start: 2000,
      end: 6000,
      attrs: {
        'gen_ai.operation.name': 'execute_tool',
        'openinference.span.kind': 'TOOL',
        'gen_ai.tool.name': 'Task',
        ...text({ 'input.value': '{"prompt":"Find the auth tests"}' }),
      },
    },
    {
      id: `${root}/subagent`,
      parent: `${root}/tool-task`,
      name: 'invoke_agent Explore',
      start: 2100,
      end: 5900,
      attrs: { 'gen_ai.operation.name': 'invoke_agent', 'openinference.span.kind': 'AGENT', 'gen_ai.agent.name': 'Explore' },
    },
    {
      id: `${root}/subagent/tool-bash`,
      parent: `${root}/subagent`,
      name: 'execute_tool Bash',
      start: 2200,
      end: 2600,
      error: true,
      attrs: {
        'gen_ai.operation.name': 'execute_tool',
        'openinference.span.kind': 'TOOL',
        'gen_ai.tool.name': 'Bash',
        'error.type': 'tool_error',
        'antiphon.tool.is_error': true,
        ...text({ 'input.value': '{"command":"npm test"}', 'output.value': 'exit 1' }),
      },
    },
    {
      id: `${root}/tool-edit`,
      parent: `${root}/attempt-1`,
      name: 'execute_tool Edit',
      start: 6000,
      end: 6200,
      attrs: {
        'gen_ai.operation.name': 'execute_tool',
        'openinference.span.kind': 'TOOL',
        'gen_ai.tool.name': 'Edit',
        'antiphon.tool.diff.hunks': 1,
        ...text({ 'antiphon.tool.diff': '--- a/auth.ts\n+++ b/auth.ts\n@@ -1 +1 @@\n-old\n+new' }),
      },
    },
    {
      id: `${root}/chat-2`,
      parent: `${root}/attempt-1`,
      name: 'chat claude-opus-4-1',
      start: 6200,
      end: 8800,
      kind: 3,
      attrs: {
        'gen_ai.operation.name': 'chat',
        'openinference.span.kind': 'LLM',
        'gen_ai.request.model': 'claude-opus-4-1',
        'gen_ai.usage.input_tokens': 500,
        'gen_ai.usage.output_tokens': 120,
        ...(content
          ? { 'output.value': 'No findings.\n…[antiphon: 1200 characters truncated]…\nDone.', 'antiphon.content.truncated': true }
          : {}),
      },
      events: [{ name: 'antiphon.turn_end', at: 8800, attrs: { 'antiphon.stop_reason': 'end_turn' } }],
    },
  ]
}

/**
 * GitHub #215 / #216: a run trace shaped like the issues' live three-round run (times in seconds, scaled to ms): 139.0 h
 * wall, of which `await-fixes` (Wait, 380 s) in round 1, `human-approve` (Gate, 103.4 h, Skipped) in round 2 and an open
 * `human-approve` (Gate, in progress, 35.4 h so far) in round 3; about 352 s of work, the third round's reviewer fan-out
 * 91 s. Costs as in #216: $3.05 in all, `review` $2.66 (general $1.18, data-loss $0.78, security $0.70), `categorise`
 * $0.30, `verify` $0.089, `select` $0.001; by round $2.10, $0.44, $0.51. Leaves carry `gen_ai.usage.cost`; the nodes,
 * iterations and root carry the `antiphon.cost_usd` roll-up, as the server exports them.
 */
export function threeRoundRunSpans(): FixtureSpan[] {
  const s = (seconds: number) => seconds * 1000
  const spans: FixtureSpan[] = []
  const node = (id: string, parent: string, name: string, kind: string, round: number, from: number, to: number, attrs: Record<string, FixtureAttr> = {}) =>
    spans.push({
      id,
      parent,
      name,
      start: s(from),
      end: s(to),
      attrs: { 'antiphon.node.id': name.split(' ')[0], 'antiphon.node.kind': kind, 'antiphon.iteration': round, ...attrs },
    })
  const call = (id: string, parent: string, from: number, to: number, cost: number, input: number, output: number) =>
    spans.push({
      id,
      parent,
      name: 'chat claude-sonnet',
      start: s(from),
      end: s(to),
      kind: 3,
      attrs: {
        'gen_ai.operation.name': 'chat',
        'gen_ai.request.model': 'claude-sonnet',
        'gen_ai.usage.input_tokens': input,
        'gen_ai.usage.output_tokens': output,
        'gen_ai.usage.cost': cost,
        'antiphon.cost_usd': cost,
        'antiphon.cost_basis': 'actual',
      },
    })
  const reviewer = (id: string, parent: string, round: number, name: string, from: number, to: number, cost: number, input: number, output: number) =>
    node(id, parent, `review ${name}`, 'Agent', round, from, to, {
      'antiphon.node.id': 'review',
      'antiphon.node.item': name,
      'gen_ai.operation.name': 'invoke_agent',
      'gen_ai.agent.name': name,
      'gen_ai.request.model': 'claude-opus',
      'gen_ai.usage.input_tokens': input,
      'gen_ai.usage.output_tokens': output,
      'gen_ai.usage.cost': cost,
      'antiphon.cost_usd': cost,
      'antiphon.cost_basis': 'actual',
    })
  const round = (n: number, from: number, costs: { categorise: number; select: number | null; verify: number | null; general: number; dataLoss: number; security: number }, fanOut: number) => {
    const it = `it${n}`
    let t = from
    node(`${it}/categorise`, it, 'categorise', 'Decision', n, t, t + 20, { 'antiphon.cost_usd': costs.categorise })
    call(`${it}/categorise/call`, `${it}/categorise`, t + 1, t + 19, costs.categorise, 60_000, 800)
    t += 20
    node(`${it}/select`, it, 'select', 'Decision', n, t, t + 5, costs.select === null ? {} : { 'antiphon.cost_usd': costs.select })
    if (costs.select !== null) call(`${it}/select/call`, `${it}/select`, t + 1, t + 4, costs.select, 500, 50)
    t += 5
    const review = costs.general + costs.dataLoss + costs.security
    node(`${it}/review`, it, 'review', 'FanOut', n, t, t + fanOut, { 'antiphon.cost_usd': review })
    reviewer(`${it}/r-general`, `${it}/review`, n, 'general', t, t + fanOut, costs.general, 400_000, 4000)
    reviewer(`${it}/r-data-loss`, `${it}/review`, n, 'data-loss', t + 1, t + fanOut - 5, costs.dataLoss, 250_000, 2500)
    reviewer(`${it}/r-security`, `${it}/review`, n, 'security', t + 2, t + fanOut - 10, costs.security, 200_000, 2000)
    t += fanOut
    node(`${it}/join`, it, 'join', 'Join', n, t, t + 1)
    t += 1
    node(`${it}/verify`, it, 'verify', 'Decision', n, t, t + (costs.verify === null ? 0 : 10), costs.verify === null ? {} : { 'antiphon.cost_usd': costs.verify })
    if (costs.verify !== null) call(`${it}/verify/call`, `${it}/verify`, t + 1, t + 9, costs.verify, 20_000, 600)
    t += costs.verify === null ? 0 : 10
    node(`${it}/needs-human-approval`, it, 'needs-human-approval', 'Code', n, t, t + 1)
    t += 1
    return { t, cost: costs.categorise + (costs.select ?? 0) + review + (costs.verify ?? 0) }
  }

  // round 1: 151 s of work, then await-fixes (Wait) 380 s
  const r1 = round(1, 0, { categorise: 0.2, select: 0.001, verify: 0.069, general: 0.8, dataLoss: 0.5, security: 0.53 }, 93)
  node('it1/await-fixes', 'it1', 'await-fixes', 'Wait', 1, r1.t + 22, r1.t + 22 + 380)
  const end1 = r1.t + 22 + 380
  // round 2: 73 s of work, then human-approve (Gate, Skipped) 103.4 h
  const r2 = round(2, end1, { categorise: 0.05, select: null, verify: 0.02, general: 0.17, dataLoss: 0.12, security: 0.08 }, 36)
  node('it2/human-approve', 'it2', 'human-approve', 'Gate', 2, r2.t, r2.t + 372_240, { 'antiphon.node.status': 'Skipped' })
  const end2 = r2.t + 372_240
  // round 3: 127 s of work with a 91 s reviewer fan-out, then human-approve (Gate, still Waiting): 35.4 h so far
  const r3 = round(3, end2, { categorise: 0.05, select: null, verify: null, general: 0.21, dataLoss: 0.16, security: 0.09 }, 91)
  const end3 = end2 + 127
  node('it3/human-approve', 'it3', 'human-approve', 'Gate', 3, end3, end3 + 127_305, { 'antiphon.node.status': 'Waiting', 'antiphon.in_progress': true })
  const end = end3 + 127_305

  const iteration = (n: number, from: number, to: number, cost: number) => ({
    id: `it${n}`,
    parent: 'run',
    name: `iteration ${n} (${n === 1 ? 'opened' : 'push'})`,
    start: s(from),
    end: s(to),
    attrs: { 'antiphon.iteration': n, 'antiphon.round': n, 'antiphon.iteration.trigger': n === 1 ? 'opened' : 'push', 'antiphon.cost_usd': cost },
  })
  const total = r1.cost + r2.cost + r3.cost
  return [
    {
      id: 'run',
      name: 'review octo/repo#7',
      start: 0,
      end: s(end),
      attrs: {
        'antiphon.run.open': true,
        'antiphon.cost_usd': total,
        'antiphon.usage.input_tokens': 2_400_000,
        'antiphon.usage.output_tokens': 24_300,
      },
    },
    iteration(1, 0, end1, r1.cost),
    iteration(2, end1, end2, r2.cost),
    iteration(3, end2, end, r3.cost),
    ...spans,
  ]
}

/** GitHub #215 / #216: fixture spans in the axis and cost layouts' form (ids are the fixture labels). */
export function fixtureAxisSpans(spans: FixtureSpan[]): { id: string; parentId: string | null; name: string; start: number; end: number; attributes: Record<string, FixtureAttr> }[] {
  return spans.map((span) => ({
    id: span.id,
    parentId: span.parent ?? null,
    name: span.name,
    start: BASE_MS + (span.start ?? 0),
    end: BASE_MS + (span.end ?? (span.start ?? 0) + 100),
    attributes: span.attrs ?? {},
  }))
}

/** A trace of `count` chat spans under one agent root, for the virtualisation test. */
export function wideTraceSpans(count: number): FixtureSpan[] {
  const spans: FixtureSpan[] = [{ id: 'root', name: 'invoke_agent wide', start: 0, end: count * 10, attrs: { 'gen_ai.operation.name': 'invoke_agent' } }]
  for (let i = 0; i < count; i++) {
    spans.push({
      id: `chat-${i}`,
      parent: 'root',
      name: `chat model-${i}`,
      start: i * 10,
      end: i * 10 + 9,
      kind: 3,
      attrs: { 'gen_ai.operation.name': 'chat', 'gen_ai.usage.input_tokens': 10, 'gen_ai.usage.output_tokens': 2 },
    })
  }
  return spans
}
