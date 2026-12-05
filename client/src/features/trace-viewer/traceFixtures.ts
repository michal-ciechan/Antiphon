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
