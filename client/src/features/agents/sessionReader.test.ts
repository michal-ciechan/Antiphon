import { describe, expect, it } from 'vitest'
import type { TranscriptEntryDto } from '../../api/sessions'
import { callsFile, callsOf, stepFile } from '../trace-viewer/readerDownloads'
import { keyMoments } from '../trace-viewer/readerModel'
import { describeText } from '../trace-viewer/readerText'
import { LONG_TRANSCRIPT } from './agentsSeed'
import { readerFromEntries } from './sessionReader'

describe('a session in the transcript viewer', () => {
  const doc = readerFromEntries(LONG_TRANSCRIPT, 'session-1')

  it('has a group per turn and says which one runs, was stopped or is done', () => {
    expect(doc.groups.map((g) => g.state)).toEqual(['done', 'done', 'stopped', 'running'])
    expect(doc.state).toBe('running')
    expect(doc.answer).toMatch(/^Fixed\./)
    expect(doc.prompt).toMatch(/^Payouts were posted twice/)
  })
  it('keeps the wait with the message that ended it, and gives a running turn no length', () => {
    expect(doc.groups[3].waitedMs).toBe(60_000)
    expect(doc.groups[3].head.durationMs).toBeNull()
    expect(describeText(doc.steps.at(-1)!.text)).toMatch(/^Running gh pr create/)
  })
  it('counts the tokens of a model call once', () => {
    expect(doc.totals.tokens).toMatchObject({ input: 9_800, output: 3_050 })
    expect(doc.groups[0].steps.filter((s) => s.tokens)).toHaveLength(2)
  })
  it('says its text is masked by the server, in the files too', () => {
    expect(doc.masked).toBe(true)
    expect(JSON.parse(callsFile(doc).text)).toMatchObject({ keysMasked: true })
  })
  it('lists what mattered', () => {
    expect(keyMoments(doc).map((m) => m.text)).toEqual([
      'Read Writer.cs', 'Changed 2 files: Writer.cs, SettleTwiceTests.cs', 'Ran tests: 1 failed', 'Ran tests: all 212 passed',
        'Stopped by a person',
      'Context compacted (auto): 168k to 31k tokens',
    ])
  })
  it('pairs a call with its result, and says when one was cut or never came', () => {
    const line = (sequence: number,
      extra: Partial<TranscriptEntryDto>): TranscriptEntryDto => ({ ...LONG_TRANSCRIPT[0], uuid: `u${sequence}`, sequence, text: null,
        ...extra })
    const cut = readerFromEntries([
      line(1, { text: 'Go' }),
      line(2, { kind: 'ToolCall', toolName: 'Read', toolUseId: 'a', toolInput: '{"file_path":"a.cs"}' }),
      line(3, { kind: 'ToolResult', toolUseId: 'a', text: 'class A…[truncated]' }),
      line(4, { kind: 'ToolCall', toolName: 'Read', toolUseId: 'b', toolInput: '{"file_path":"b.cs"}' }),
      line(5, { kind: 'TurnEnd', stopReason: 'max_tokens' }),
    ], 's')
    expect(cut.steps.map((s) => s.gaps)).toEqual([['The output was cut at 4,000 characters when it was recorded.'],
      ['No result was recorded for this call.']])
    expect(cut.gaps).toEqual(['1 long tool call was cut short when recorded.', '1 call has no recorded result.'])
    expect(cut.groups[0].reason).toBe('ended early: max tokens')
    expect(stepFile(cut, cut.steps[0], 'output')?.text).toBe('class A…[truncated]')
    expect(callsOf(cut)).toHaveLength(2)
  })
})
