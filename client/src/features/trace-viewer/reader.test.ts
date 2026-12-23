import { describe, expect, it, vi } from 'vitest'
import { reviewerTranscript } from '../review/transcriptStorySeed'
import { answerFile, callsFile, everythingFile, promptFile, readableFile, saveFile, stepFile } from './readerDownloads'
import { keyMoments, readerFromTrace, type ReaderDoc } from './readerModel'
import { describeText, describeTool, reviewAnswer, testCounts } from './readerText'
import { oneShotReviewerSpans, otlpDocument } from './traceFixtures'

const read = (state: 'done' | 'failed' | 'running' = 'done',
  content = true) => readerFromTrace(otlpDocument(reviewerTranscript(content, state)), 'pr-7-concurrency') as ReaderDoc
const words = (doc: ReaderDoc) => doc.steps.map((s) => describeText(s.text))

describe('what a tool call says', () => {
  const say = (name: string, input: object | string, output: string | null = 'ok', state: 'done' | 'failed' | 'running' = 'done') =>
    describeText(describeTool(name, typeof input === 'string' ? input : JSON.stringify(input), output, state))
  it('names the file, the command or the pattern', () => {
    expect(say('Read', { file_path: 'src/Refunds/RefundService.cs' })).toBe('Read RefundService.cs')
    expect(say('Read', { file_path: 'C:\\src\\Gone.cs' }, null, 'failed')).toBe('Could not read Gone.cs')
    expect(say('Grep', { pattern: 'Settle' }, 'src/a.cs:3\nsrc/b.cs:9')).toBe('Searched for Settle: 2 places')
    expect(say('Grep', { pattern: 'Settle' }, 'No matches found')).toBe('Searched for Settle')
    expect(say('shell', { command: ['git', 'status'] })).toBe('Ran git status')
    expect(say('Bash', { command: 'gh pr create' }, null, 'running')).toBe('Running gh pr create')
    expect(say('mcp__easel__chart', {})).toBe('Used chart')
  })
  it('reads arguments the server cut short', () => {
    expect(say('Write', '{"file_path":"src/Big.cs","content":"public class …[truncated]')).toBe('Wrote Big.cs')
  })
  it('says how a test run went, and does not take other commands for tests', () => {
    const command = 'dotnet run --project tests/Refunds.Tests'
    expect(say('Bash', { command }, 'Failed! total: 3, failed: 1, succeeded: 2', 'failed')).toBe('Ran tests: 1 of 3 failed')
    expect(say('Bash', { command }, '212 passed, 0 failed (61s)')).toBe('Ran tests: all 212 passed')
    expect(say('Bash', { command }, 'The build failed.', 'failed')).toBe('Ran tests: failed')
    expect(say('Bash', { command: 'cat tests/a.cs' })).toBe('Ran cat tests/a.cs')
  })
  it('counts tests in the runners people use', () => {
    expect(testCounts(' Test Files  1 failed | 3 passed (4)\n      Tests  2 failed | 20 passed (22)')).toEqual({ failed: 2, total: 22 })
    expect(testCounts('Failed!  - Failed:     1, Passed:    22, Skipped:     0, Total:    23')).toEqual({ failed: 1, total: 23 })
    expect(testCounts('nothing here')).toBeNull()
  })
})

describe('a reviewer’s answer', () => {
  it('is read from JSON and from the @abf text', () => {
    const abf = '@abf 1 review-findings/1.0\n=== finding F1\ncheck: SEED-1\nseverity: major\nconfidence: 0.9\nfile: src/lease.cs\n'
      + 'title: Renewal races expiry\n'
      + '--- body\nIt can run late.\ntitle: not a field\n=== checks\nSEED-1 finding F1\nSEED-2 pass\n=== end\n'
    expect(reviewAnswer(abf)).toEqual({
      findings: [{ title: 'Renewal races expiry', severity: 'major', file: 'src/lease.cs', line: null, checkId: 'SEED-1', confidence: 0.9,
        body: 'It can run late.\ntitle: not a field' }],
      checks: [{ id: 'SEED-1', result: 'finding' }, { id: 'SEED-2', result: 'pass' }],
    })
    expect(reviewAnswer('{"findings":[]}')).toEqual({ findings: [], checks: [] })
    expect(reviewAnswer('All good.')).toBeNull()
  })
})

describe('a reviewer’s transcript', () => {
  it('has the last attempt’s prompt and answer, and a group per attempt', () => {
    const doc = read()
    expect(doc.state).toBe('done')
    expect(doc.prompt).toMatch(/^Review lumen/)
    expect(reviewAnswer(doc.answer)?.findings).toHaveLength(1)
    expect(doc.groups.map((g) => [g.title, g.state, g.reason])).toEqual([['Attempt 1', 'failed', 'runner seat lost: the runner restarted'],
      ['Attempt 2', 'done', null]])
    expect(words(doc)).toContain('Ran tests: 1 of 3 failed')
    expect(words(doc).at(-1)).toBe('Answered: 1 finding')
  })
  it('lists what mattered in the order it happened', () => {
    expect(keyMoments(read()).map((m) => [m.text, m.tone])).toEqual([
      ['Attempt 1 failed: runner seat lost: the runner restarted', 'bad'],
      ['Read 2 files: RefundService.cs, AutoRefundJob.cs', 'plain'],
      ['Could not read RefundConfiguration.g.cs', 'bad'],
      ['Ran tests: 1 of 3 failed', 'bad'],
      ['Asked a helper: Find every caller that can refund one payment twice at the same time.', 'plain'],
      ['Answered: 1 finding', 'plain'],
      ['Context shortened at 152k tokens', 'warn'],
    ])
  })
  it('knows a cut answer, a failure and a run that has not ended', () => {
    const failed = read('failed')
    expect([failed.state, failed.reason, failed.answerCut]).toEqual(['failed', 'the answer was not valid review-findings/1 JSON', true])
    expect(failed.gaps).toEqual(['The server cut long text short in 1 step.'])
    expect([read('running').state, read('running').answer]).toEqual(['running', null])
  })
  it('puts a helper started by a tool call on one row, its own steps under it', () => {
    const doc = readerFromTrace(otlpDocument(oneShotReviewerSpans(true)), 'x') as ReaderDoc
    expect(doc.steps.map((s) => [s.depth, describeText(s.text)])).toEqual([
      [0, 'Let me look at the diff.'], [0, 'Asked a helper: Find the auth tests'], [1, 'Ran tests: failed'], [0, 'Edited a file'],
        [0, 'No findings.'],
    ])
  })
})

describe('downloaded files', () => {
  const doc = read()
  const tests = doc.steps.find((s) => s.text.icon === 'test')!
  it('hold the prompt and the final output exactly as sent', () => {
    expect(promptFile(doc)).toEqual({ name: 'pr-7-concurrency-prompt.txt', type: 'text/plain', text: doc.prompt })
    expect(answerFile(doc)).toEqual({ name: 'pr-7-concurrency-final-output.json', type: 'application/json', text: doc.answer })
    expect(answerFile(doc, 'whole')?.text).toBe('whole')
    expect(answerFile(read('running'))).toBeNull()
  })
  it('hold one step’s raw input and output', () => {
    expect(stepFile(doc, tests, 'input')).toEqual({ name: 'pr-7-concurrency-step-06-bash-input.json', type: 'application/json',
      text: '{"command":"dotnet run --project tests/Refunds.Tests"}' })
    expect(stepFile(doc, tests, 'output')?.text).toBe(tests.output)
    expect(stepFile(doc, tests, 'thinking')).toBeNull()
    expect(JSON.parse(stepFile(doc, tests, 'all')!.text)).toMatchObject({ n: 6, tool: 'Bash', failed: true, input: tests.input,
      output: tests.output, source: { name: 'execute_tool Bash' } })
  })
  it('hold every call in order, attempts included', () => {
    const { calls } = JSON.parse(callsFile(
      doc).text) as { calls: { kind: string; tool: string | null; input: string | null; 'Error output'?: string }[] }
    expect(calls).toHaveLength(12)
    expect(calls[0]).toMatchObject({ kind: 'attempt', 'Error output': 'connection to runner server2 closed (exit 137)' })
    expect(calls.map((c) => c.tool).filter(Boolean)).toEqual(['Read', 'Grep', 'Read', 'Bash', 'Grep', 'Read'])
  })
  it('hold everything, with the server’s data untouched and what is missing said', () => {
    const failed = read('failed')
    const all = JSON.parse(everythingFile(failed).text) as Record<string, unknown>
    expect(all).toMatchObject({ keysMasked: true, state: 'failed', prompt: failed.prompt, finalOutput: failed.answer, missing: failed.gaps,
      groups: [{ title: 'Attempt 1' }, { title: 'Attempt 2' }] })
    expect(all.source).toEqual(failed.source)
  })
  it('hold a version to read whose code blocks survive backticks in the text', () => {
    const step = { ...tests, output: 'a ```js block' }
    const text = readableFile({ ...doc, groups: [{ ...doc.groups[1], steps: [step] }] }).text
    expect(text).toContain('````\na ```js block\n````')
    expect(text).toContain('### Ran tests: 1 of 3 failed')
  })
  it('are saved under their name', async () => {
    const blobs: Blob[] = []
    vi.stubGlobal('URL', Object.assign(URL, { createObjectURL: (b: Blob) => (blobs.push(b), 'blob:x'), revokeObjectURL: () => {} }))
    const saved: string[] = []
    const click = vi.spyOn(HTMLAnchorElement.prototype,
      'click').mockImplementation(function (this: HTMLAnchorElement) { saved.push(this.download) })
    saveFile(promptFile(doc)!)
    expect(saved).toEqual(['pr-7-concurrency-prompt.txt'])
    expect(blobs[0].size).toBe(new Blob([doc.prompt!]).size)
    click.mockRestore()
    vi.unstubAllGlobals()
  })
})
