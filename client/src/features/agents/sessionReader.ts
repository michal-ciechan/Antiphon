import type { TranscriptEntryDto } from '../../api/sessions'
import { describeSaid, sumTokens, type ReaderDoc, type ReaderGroup, type ReaderStep, type ReaderTokens } from '../trace-viewer/readerModel'
import { describeTool, firstLine } from '../trace-viewer/readerText'
import { buildTurns, computeTurnMetrics, isInterruptPrompt, isWorking, ts, type Turn, type TurnMetrics } from './transcriptModel'

/** The runner ends a tool's input (10,000 characters) or result (4,000) with this when it cut it. */
const cutOff = (text: string | null | undefined) => !!text?.endsWith('…[truncated]')

const blank = {
  depth: 0, durationMs: null, failed: false, running: false, cost: null, model: null, toolName: null, input: null, output: null,
  thinking: null, thinkingChars: 0, diff: null, extra: [], shortened: null, gaps: [],
}

/**
 * A session's stored lines as the reader shows them: one group per turn. `startMs` stays the wall clock. `partial`: older lines exist
 * that are not loaded, so the first message here is not the original prompt.
 */
export function readerFromEntries(entries: TranscriptEntryDto[], name: string, partial = false): ReaderDoc {
  const working = isWorking(entries)
  const results = new Map(entries.filter((e) => e.kind === 'ToolResult' && e.toolUseId).map((e) => [e.toolUseId, e]))
  const turns = buildTurns(entries)
  const metrics = computeTurnMetrics(turns)
  const groups = turns.map((turn, i) => turnGroup(turn, metrics[i], results, working && i === turns.length - 1, partial))
  const steps = groups.flatMap((g) => g.steps)
  const last = groups.at(-1)
  const answer = [...groups].reverse().find((g) => g.head.output)?.head.output ?? null
  const missing = steps.filter((s) => s.kind === 'tool' && s.output === null && !s.running).length
  const cut = steps.filter((s) => cutOff(s.input) || cutOff(s.output)).length
  return {
    masked: true, name, state: working ? 'running' : last?.state ?? 'done', reason: last?.reason ?? null, groups, steps,
    source: entries, startMs: ts(entries.find((e) => e.timestamp)), prompt: partial ? null : turns.find((t) => t.prompt)?.prompt?.text ?? null, answer,
    promptCut: false, answerCut: false,
    totals: { model: null, tokens: sumTokens(groups.map((g) => g.head.tokens)), costUsd: null, durationMs: null, exitCode: null },
    gaps: [
      ...(partial ? ['Older lines of this session are not loaded, so they are not in here.'] : []),
      ...(cut ? [`${cut} long tool ${cut === 1 ? 'call was' : 'calls were'} cut short when recorded.`] : []),
      ...(missing ? [`${missing} ${missing === 1 ? 'call has' : 'calls have'} no recorded result.`] : []),
    ],
  }
}

function turnGroup(
  turn: Turn, metrics: TurnMetrics, results: Map<string | null, TranscriptEntryDto>, live: boolean, partial: boolean,
): ReaderGroup {
  const counted = new Set<string>()
  /** Lines of one model call repeat its tokens; the first line shown carries them. */
  const tokensOf = (e: TranscriptEntryDto): ReaderTokens | null => {
    if (!e.apiCallId || counted.has(e.apiCallId) || (e.inputTokens == null && e.outputTokens == null)) return null
    counted.add(e.apiCallId)
    return { input: e.inputTokens ?? 0, output: e.outputTokens ?? 0, cacheRead: e.cacheReadTokens ?? 0,
      cacheWrite: e.cacheCreationTokens ?? 0 }
  }
  const steps = turn.items.flatMap((e): ReaderStep[] => {
    const step = { ...blank, id: `line-${e.sequence}`, startMs: ts(e), tokens: tokensOf(e), raw: e }
    switch (e.kind) {
      case 'Thinking':
        return [{ ...step, kind: 'thinking', text: { icon: 'think', verb: 'Thought', target: '' }, thinking: e.text,
          thinkingChars: e.text?.length ?? 0 }]
      case 'AssistantText':
        return [{ ...step, kind: 'say', text: describeSaid(e.text ?? ''), output: e.text }]
      case 'QueuedUserPrompt':
        return [{ ...step, kind: 'queued',
          text: { icon: 'person', verb: '', target: firstLine(e.text ?? ''), full: e.text ?? '', note: 'sent while it was working' },
            input: e.text }]
      case 'CompactBoundary': {
        const said = e.text ?? 'Context shortened'
        return [{ ...step, kind: 'note', text: { icon: 'plan', verb: '', target: said }, shortened: said }]
      }
      case 'ToolCall': {
        const result = e.toolUseId ? results.get(e.toolUseId) : undefined
        const start = ts(e)
        const end = ts(result)
        const running = live && !result
        const failed = result?.toolIsError === true
        return [{
          ...step, kind: 'tool', toolName: e.toolName, input: e.toolInput, output: result?.text ?? null, failed, running,
          text: describeTool(e.toolName, e.toolInput, result?.text ?? null, failed ? 'failed' : running ? 'running' : 'done'),
          durationMs: start !== null && end !== null && end >= start ? end - start : null,
          gaps: [
            ...(cutOff(e.toolInput) ? ['The input was cut at 10,000 characters when it was recorded.'] : []),
            ...(cutOff(result?.text) ? ['The output was cut at 4,000 characters when it was recorded.'] : []),
            ...(result || running ? [] : ['No result was recorded for this call.']),
          ],
          raw: result ? { call: e, result } : e,
        }]
      }
      default:
        return []
    }
  })
  const stopped = !!turn.ended && isInterruptPrompt(turn.ended)
  const early = turn.ended?.stopReason && !/^(end_turn|stop_sequence|tool_use|stop|completed)$/.test(turn.ended.stopReason)
    ? turn.ended.stopReason : null
  const said = turn.items.filter((e) => e.kind === 'AssistantText' && e.text).map((e) => e.text).join('\n\n')
  const start = ts(turn.prompt) ?? ts(turn.items[0])
  const total = { input: metrics.inputTokens, output: metrics.outputTokens, cacheRead: metrics.cacheReadTokens,
    cacheWrite: metrics.cacheCreationTokens }
  const prompt = turn.prompt?.text ?? null
  return {
    id: turn.key, title: turn.title ?? '', state: live ? 'running' : stopped ? 'stopped' : 'done',
    reason: early && !stopped ? `ended early: ${early.replaceAll('_', ' ')}` : null,
    waitedMs: metrics.idleBeforeMs, modelCalls: metrics.apiCalls, steps,
    head: {
      ...blank, id: turn.key, kind: 'turn',
        text: { icon: 'person', verb: '', target: firstLine(prompt ?? (partial ? 'This turn began in older lines' : 'Before the first message')), full: prompt ?? undefined },
      startMs: start, durationMs: metrics.durationMs, running: live, tokens: metrics.apiCalls > 0 ? sumTokens([total]) : null,
        input: prompt, output: said || null,
      raw: turn,
    },
  }
}
