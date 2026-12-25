import { describe, expect, it } from 'vitest'
import { fixtureSpanId, oneShotReviewerSpans, otlpDocument, type FixtureSpan } from './traceFixtures'
import { buildTranscriptTrace, filterErrorSpans, filterTranscriptSpans, visibleRows } from './traceModel'

const id = fixtureSpanId

function trace(spans: FixtureSpan[] = oneShotReviewerSpans()) {
  return buildTranscriptTrace(otlpDocument(spans))
}

describe('buildTranscriptTrace (GitHub #147)', () => {
  it('nests attempts, calls, tools and a sub-agent under its Task tool span', () => {
    const built = trace()

    expect(built.roots).toHaveLength(1)
    const root = built.roots[0]
    expect(root.title).toBe('invoke_agent security')
    const attempt = root.children[0]
    expect(attempt.metadata.attempt).toBe(1)
    expect(attempt.children.map((span) => span.title)).toEqual([
      'chat claude-opus-4-1',
      'execute_tool Task',
      'execute_tool Edit',
      'chat claude-opus-4-1',
    ])
    const task = attempt.children[1]
    expect(task.metadata.kind).toBe('tool')
    expect(task.children).toHaveLength(1)
    const subagent = task.children[0]
    expect(subagent.title).toBe('invoke_agent Explore')
    expect(subagent.metadata.kind).toBe('agent')
    expect(subagent.metadata.subagent).toBe(true)
    expect(subagent.metadata.depth).toBe(3)
    expect(subagent.children[0].metadata.toolName).toBe('Bash')
    expect(built.spans).toHaveLength(8)
    expect(built.byId.get(id('execution/subagent'))).toBe(subagent)
  })

  it('flags a failed tool call and rolls it up to every ancestor, counting tool errors on the root and agents', () => {
    const built = trace()
    const bash = built.byId.get(id('execution/subagent/tool-bash'))!
    expect(bash.metadata.isError).toBe(true)
    expect(bash.status).toBe('error')
    expect(bash.metadata.errorType).toBe('tool_error')

    const root = built.roots[0]
    expect(root.metadata.descendantErrors).toBe(1)
    expect(root.metadata.toolErrors).toBe(1)
    expect(built.byId.get(id('execution/attempt-1'))!.metadata.toolErrors).toBe(1)
    expect(built.byId.get(id('execution/subagent'))!.metadata.toolErrors).toBe(1)
    const task = built.byId.get(id('execution/tool-task'))!
    expect(task.metadata.descendantErrors).toBe(1)
    expect(task.metadata.toolErrors).toBe(0)
    expect(built.byId.get(id('execution/chat-1'))!.metadata.descendantErrors).toBe(0)

    expect(built.summary.errors).toBe(1)
    expect(built.summary.toolErrors).toBe(1)
  })

  it("prefers the server's roll-up attributes when the export carries them", () => {
    const spans = oneShotReviewerSpans()
    spans[0] = { ...spans[0], attrs: { ...spans[0].attrs, 'antiphon.descendant_errors': 3, 'antiphon.tool_errors': 2 } }
    const root = trace(spans).roots[0]
    expect(root.metadata.descendantErrors).toBe(3)
    expect(root.metadata.toolErrors).toBe(2)
  })

  it('keeps a compaction event as a marker on its span and counts it on the summary', () => {
    const built = trace()
    const chat = built.byId.get(id('execution/chat-1'))!
    expect(chat.metadata.compactions.map((event) => event.name)).toEqual(['antiphon.compaction'])
    expect(chat.metadata.compactions[0].attributes['antiphon.compaction.trigger']).toBe('auto')
    expect(chat.metadata.events.map((event) => event.name)).toEqual(['antiphon.user_prompt', 'antiphon.compaction'])
    expect(built.summary.compactions).toBe(1)
  })

  it('surfaces the truncation markers: spans omitted, a truncated event, a cut value and omitted content', () => {
    const spans = oneShotReviewerSpans(true)
    spans[0] = {
      ...spans[0],
      attrs: { ...spans[0].attrs, 'antiphon.trace.spans_omitted': 12, 'antiphon.content.spans_omitted': 4 },
      events: [{ name: 'antiphon.trace.truncated', attrs: { 'antiphon.trace.spans_omitted': 12 } }],
    }
    spans[2] = { ...spans[2], attrs: { ...spans[2].attrs, 'antiphon.content.omitted': true } }
    const built = trace(spans)

    const root = built.roots[0]
    expect(root.metadata.traceTruncated).toBe(true)
    expect(root.metadata.spansOmitted).toBe(12)
    expect(built.summary.spansOmitted).toBe(12)
    expect(built.summary.contentSpansOmitted).toBe(4)
    expect(built.byId.get(id('execution/chat-2'))!.metadata.contentTruncated).toBe(true)
    expect(built.byId.get(id('execution/chat-2'))!.output).toContain('[antiphon: 1200 characters truncated]')
    expect(built.byId.get(id('execution/chat-1'))!.metadata.contentOmitted).toBe(true)
    expect(built.summary.truncatedValues).toBe(1)
  })

  it('summarises the root: model, tokens, cost, duration and exit code', () => {
    const { summary } = trace()
    expect(summary.title).toBe('invoke_agent security')
    expect(summary.model).toBe('claude-opus-4-1')
    expect(summary.inputTokens).toBe(1500)
    expect(summary.outputTokens).toBe(320)
    expect(summary.costUsd).toBeCloseTo(0.1234)
    expect(summary.durationMs).toBe(9000)
    expect(summary.exitCode).toBe(0)
    expect(summary.callStatus).toBe('completed')
    expect(summary.spanCount).toBe(8)
  })

  it('reads content only when the export has it: thinking, input and output, the diff', () => {
    const off = trace()
    const chatOff = off.byId.get(id('execution/chat-1'))!
    expect(chatOff.input).toBeUndefined()
    expect(chatOff.metadata.thinkingText).toBeNull()
    expect(chatOff.metadata.thinkingChars).toBe(42)
    expect(chatOff.reasoning).toEqual({ content: '', tokens: undefined })

    const on = trace(oneShotReviewerSpans(true))
    const chat = on.byId.get(id('execution/chat-1'))!
    expect(chat.input).toBe('Review the security of this change.')
    expect(chat.output).toBe('Let me look at the diff.')
    expect(chat.reasoning?.content).toBe('The change touches auth.')
    expect(on.byId.get(id('execution/tool-edit'))!.metadata.diff).toContain('+new')
    expect(on.byId.get(id('execution/chat-1'))!.metadata.inputTokens).toBe(1000)
  })

  it('keeps a span whose parent is missing from the export as a root', () => {
    const built = trace([
      { id: 'a', name: 'invoke_agent a' },
      { id: 'orphan', parent: 'not-exported', name: 'chat lost', attrs: { 'gen_ai.operation.name': 'chat' } },
    ])
    expect(built.roots.map((span) => span.title)).toEqual(['invoke_agent a', 'chat lost'])
  })

  it('lists the visible rows of the expanded spans only, in order', () => {
    const built = trace()
    const all = new Set(built.spans.filter((span) => span.children.length).map((span) => span.id))
    expect(visibleRows(built.roots, all).map((row) => row.span.title)).toEqual([
      'invoke_agent security',
      'invoke_agent claude-cli',
      'chat claude-opus-4-1',
      'execute_tool Task',
      'invoke_agent Explore',
      'execute_tool Bash',
      'execute_tool Edit',
      'chat claude-opus-4-1',
    ])
    all.delete(id('execution/tool-task'))
    const rows = visibleRows(built.roots, all)
    expect(rows.map((row) => row.span.title)).not.toContain('invoke_agent Explore')
    expect(rows.find((row) => row.span.title === 'execute_tool Task')).toMatchObject({ depth: 2, hasChildren: true, expanded: false })
  })

  it('filters by name or tool keeping ancestors, and to failures only', () => {
    const built = trace()
    const bash = filterTranscriptSpans(built.roots, 'bash')
    expect(bash[0].children[0].children[0].children[0].children[0].title).toBe('execute_tool Bash')
    expect(bash[0].children[0].children).toHaveLength(1)

    const failures = filterErrorSpans(built.roots)
    expect(failures[0].children[0].children.map((span) => span.title)).toEqual(['execute_tool Task'])
  })
})
