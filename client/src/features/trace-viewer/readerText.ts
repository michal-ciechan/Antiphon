/** What a transcript step says on screen: "Read RefundService.cs", "Ran tests: 1 of 3 failed". */

export type StepIcon =
  | 'read' | 'search' | 'edit' | 'test' | 'run' | 'web' | 'helper' | 'say' | 'think' | 'plan' | 'answer' | 'person' | 'tool' | 'attempt'

export interface StepText {
  icon: StepIcon
  /** "Read", "Ran tests"; empty when the words themselves are the row (something the model said). */
  verb: string
  /** What it was done to: a file name, a command, a pattern. */
  target: string
  /** How it went, when that can be read from the output: "1 of 3 failed". */
  note?: string
  bad?: boolean
  /** The whole target when `target` is shortened. */
  full?: string
}

const baseName = (path: string) => path.split(/[\\/]/).filter(Boolean).at(-1) ?? path
export const firstLine = (text: string) => text.split('\n').map((l) => l.trim()).find(Boolean) ?? ''

function fields(input: string | null): Record<string, unknown> {
  if (!input) return {}
  try {
    const parsed: unknown = JSON.parse(input)
    return parsed && typeof parsed === 'object' && !Array.isArray(parsed) ? (parsed as Record<string, unknown>) : {}
  } catch {
    // Arguments cut short by the server are not JSON any more; the fields before the cut still are.
    return Object.fromEntries([...input.matchAll(/"(\w+)":\s*"((?:[^"\\]|\\.)*)/g)].map((m) => [m[1],
      m[2].replaceAll('\\n', '\n').replaceAll('\\"', '"')]))
  }
}

function pick(from: Record<string, unknown>, ...keys: string[]): string {
  for (const key of keys) {
    const value = from[key]
    if (typeof value === 'string' && value) return value
    if (Array.isArray(value) && value.length && value.every((v) => typeof v === 'string')) return value.join(' ')
  }
  return ''
}

const RUNNER = /\b(dotnet|npm|npx|pnpm|yarn|bun|vitest|jest|pytest|tunit|playwright|go|cargo|make|mvn|gradle|gradlew|scripts\/antiphon)\b/i
const TESTS = /\b(tests?|vitest|jest|pytest|test-client|playwright)\b|[./\\-]tests?\b/i
export const isTestCommand = (command: string) => RUNNER.test(command) && TESTS.test(command)

/** Pass and fail counts in a test run's output (dotnet, vitest, jest, pytest), or null when it has none. */
export function testCounts(output: string): { failed: number; total: number } | null {
  const last = (pattern: RegExp) => {
    const found = [...output.matchAll(pattern)].at(-1)
    return found ? Number(found[1]) : null
  }
  const total = last(/\btotal:\s*(\d+)/gi)
  const failedOf = last(/\bfailed:\s*(\d+)/gi)
  if (total !== null && failedOf !== null) return { failed: failedOf, total }
  const line = output.split('\n').filter((l) => /\d+ (passed|failed)/.test(l) && !/test files/i.test(l)).at(-1)
  if (line) {
    const count = (word: string) => Number(new RegExp(`(\\d+) ${word}`).exec(line)?.[1] ?? 0)
    return { failed: count('failed'), total: count('failed') + count('passed') }
  }
  const failed = output.match(/^\s*(failed|✗|×)\s/gim)?.length ?? 0
  const passed = output.match(/^\s*(passed|✓|√)\s/gim)?.length ?? 0
  return failed + passed > 0 ? { failed, total: failed + passed } : null
}

function testNote(output: string | null, failed: boolean): Pick<StepText, 'note' | 'bad'> {
  const counts = output ? testCounts(output) : null
  if (!counts) return failed ? { note: 'failed', bad: true } : {}
  if (counts.failed === 0) return failed ? { note: 'failed', bad: true } : { note: `all ${counts.total} passed` }
  return { note: counts.total > counts.failed ? `${counts.failed} of ${counts.total} failed` : `${counts.failed} failed`, bad: true }
}

export const helperText = (task: string, failed: boolean): StepText => ({
  icon: 'helper', verb: task ? 'Asked a helper:' : 'Asked a helper', target: task, ...(failed ? { note: 'failed', bad: true } : {}),
})

type State = 'done' | 'failed' | 'running'
const verb = (state: State, done: string, doing: string, tried: string) => (state === 'done' ? done : state === 'running' ? doing
  : `Could not ${tried}`)

/** A tool call in words. `input` is the call's raw arguments; null when they were not sent. */
export function describeTool(name: string | null, input: string | null, output: string | null, state: State): StepText {
  const tool = (name ?? 'tool').replace(/^mcp__.+?__/, '')
  const key = tool.toLowerCase().replace(/[^a-z]/g, '')
  const args = fields(input)
  const path = pick(args, 'file_path', 'path', 'notebook_path', 'filename', 'target_file')
  const file = { target: path ? baseName(path) : 'a file', full: path || undefined }

  if (/^(read|readfile|view|notebookread|openfile|cat)$/.test(key)) return { icon: 'read', verb: verb(state, 'Read', 'Reading', 'read'),
    ...file }
  if (/^(write|writefile|createfile)$/.test(key)) return { icon: 'edit', verb: verb(state, 'Wrote', 'Writing', 'write'), ...file }
  if (/^(edit|multiedit|editfile|notebookedit|strreplace|searchreplace)$/.test(key))
    return { icon: 'edit', verb: verb(state, 'Edited', 'Editing', 'edit'), ...file }
  if (key === 'applypatch') {
    const files = [...(input ?? '').matchAll(/\*\*\* (?:Update|Add|Delete) File: ([^\n\\"]+)/g)].map((m) => baseName(m[1].trim()))
    return { icon: 'edit', verb: verb(state, 'Edited', 'Editing', 'edit'), target: files.join(', ') || 'files' }
  }
  if (/^(grep|glob|search|ripgrep|codebasesearch|filesearch|listdir|ls)$/.test(key)) {
    const pattern = pick(args, 'pattern', 'query', 'regex', 'glob', 'path')
    const lines = output?.trim() ? output.trim().split('\n') : []
    const hits = state === 'done' && lines.length > 0 && lines.every((l) => /^[^\s:]+\.\w+(:\d+.*)?$/.test(l.trim())) ? lines.length : 0
    return {
      icon: 'search', verb: verb(state, pattern ? 'Searched for' : 'Searched', 'Searching for', 'search for'), target: pattern
        || (state === 'done' ? '' : 'text'),
      ...(hits ? { note: `${hits} ${hits === 1 ? 'place' : 'places'}` } : {}),
    }
  }
  if (/^(websearch|webfetch|fetch|browse)$/.test(key))
    return { icon: 'web', verb: verb(state, 'Looked up', 'Looking up', 'look up'), target: pick(args, 'url', 'query') || 'the web' }
  if (/^(bash|shell|execcommand|powershell|runcommand|localshell|localshellcall|runterminalcmd|terminal|commandexecution)$/.test(key)) {
    const command = pick(args, 'command', 'cmd', 'script').replace(/^cd\s+\S+\s*&&\s*/, '')
    if (isTestCommand(command))
      return { icon: 'test', verb: state === 'running' ? 'Running tests' : 'Ran tests', target: '', full: command,
        ...(state === 'running' ? {} : testNote(output, state === 'failed')) }
    return {
      icon: 'run', verb: state === 'running' ? 'Running' : 'Ran', target: firstLine(command) || 'a command', full: command || undefined,
      ...(state === 'failed' ? { note: 'failed', bad: true } : {}),
    }
  }
  if (/^(task|agent|spawnagent)$/.test(key))
    return helperText(firstLine(pick(args, 'description', 'prompt', 'message')), state === 'failed')
  if (/^(todowrite|updateplan|taskcreate|taskupdate)$/.test(key)) return { icon: 'plan', verb: 'Updated its plan', target: '' }
  if (key === 'skill') return { icon: 'tool', verb: verb(state, 'Used the skill', 'Using the skill', 'use the skill'),
    target: pick(args, 'skill', 'name') }
  return {
    icon: 'tool', verb: verb(state, 'Used', 'Using', 'use'), target: tool,
    ...(input ? { full: `${tool} ${input}` } : {}),
  }
}

export const describeText = (text: StepText) => [text.verb, text.target].filter(Boolean).join(' ')
  + (text.note ? `${text.verb || text.target ? ': ' : ''}${text.note}` : '')

// ------------------------------------------------------------------ a reviewer's answer

export interface AnswerFinding {
  title: string
  severity: string
  file: string | null
  line: number | null
  checkId: string | null
  confidence: number | null
  body: string | null
}

export interface ReviewAnswer {
  findings: AnswerFinding[]
  checks: { id: string; result: string }[]
}

const text = (value: unknown) => (typeof value === 'string' && value.trim() ? value.trim() : null)
const number = (value: unknown) => {
  const n = typeof value === 'number' ? value : typeof value === 'string' && value.trim() ? Number(value) : NaN
  return Number.isFinite(n) ? n : null
}
const toFinding = (f: Record<string, unknown>): AnswerFinding => ({
  title: text(f.title) ?? 'Finding without a title', severity: (text(f.severity) ?? 'unknown').toLowerCase(), file: text(f.file),
    line: number(f.line),
  checkId: text(f.checkId ?? f.check) === 'none' ? null : text(f.checkId ?? f.check), confidence: number(f.confidence), body: text(f.body),
})

/** The findings in a reviewer's answer, in either form reviewers write (JSON, or the `@abf` text blocks); null for any other text. */
export function reviewAnswer(answer: string | null): ReviewAnswer | null {
  if (!answer) return null
  if (answer.trimStart().startsWith('@abf') && answer.includes('review-findings')) return abfAnswer(answer)
  try {
    const parsed = JSON.parse(answer) as { findings?: unknown; checks?: unknown } | null
    if (!parsed || !Array.isArray(parsed.findings)) return null
    const checks = parsed.checks && typeof parsed.checks === 'object' && !Array.isArray(parsed.checks) ? Object.entries(parsed.checks) : []
    return {
      findings: parsed.findings.filter((f): f is Record<string, unknown> => !!f && typeof f === 'object').map(toFinding),
      checks: checks.flatMap(([id, result]) => (typeof result === 'string' ? [{ id, result }] : [])),
    }
  } catch {
    return null
  }
}

function abfAnswer(answer: string): ReviewAnswer {
  const findings: AnswerFinding[] = []
  const checks: ReviewAnswer['checks'] = []
  let current: Record<string, string> | null = null
  let block: string | null = null
  const close = () => {
    if (current) findings.push(toFinding(current))
    current = null
  }
  let inChecks = false
  for (const line of answer.split(/\r?\n/)) {
    const section = /^=== (\w+)/.exec(line)
    if (section) {
      close()
      block = null
      inChecks = section[1] === 'checks'
      if (section[1] === 'finding') current = {}
    } else if (inChecks) {
      const check = /^(\S+)\s+(\S+)/.exec(line)
      if (check) checks.push({ id: check[1], result: check[2] })
    } else if (current) {
      const part = /^--- (\w+)/.exec(line)
      const field = block ? null : /^(\w+):\s*(.*)$/.exec(line)
      if (part) block = part[1]
      else if (block) current[block] = `${current[block] ?? ''}${line}\n`
      else if (field) current[field[1]] = field[2]
    }
  }
  close()
  return { findings, checks }
}
