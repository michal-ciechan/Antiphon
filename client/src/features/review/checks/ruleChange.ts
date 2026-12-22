/** One dispute behind a suggested change. The server keeps these as links to the threads; the rest is what this view would need from it. */
export interface RuleChangeDispute {
  repo: string
  prNumber: number
  findingKey: string
  title: string
  login: string
  name: string | null
  /** What the person said, short. */
  said: string
  /** `person`: the finding was dropped. `antiphon`: it stood. */
  won: 'person' | 'antiphon'
  threadUrl: string | null
  at: string
}

/** A suggested change to a check: `GET /api/review-learn/proposals` plus the fields marked "not sent yet". */
export interface RuleChange {
  id: string
  /** `ReviewLearnStatuses` */
  status: string
  /** `ReviewLearnKinds` */
  kind: string
  repo: string
  repos: string[]
  layerKind: string
  checkId: string | null
  pathGlob: string | null
  filePath: string | null
  summary: string | null
  why: string | null
  patchText: string | null
  pullRequestNumber: number | null
  pullRequestUrl: string | null
  layerRepo: string | null
  problem: string | null
  createdAt: string
  /** Not sent yet. */
  checkTitle?: string | null
  /** Not sent yet: in the last 90 days, how often the check was raised and how often a person dismissed it. */
  raised?: number
  dismissed?: number
  /** Not sent yet. */
  disputes?: RuleChangeDispute[]
  /** Sent as an A/B table; these two numbers are what a reader needs from it. */
  replay?: { falseAlarmsGone: number; falseAlarms: number; realLost: number; real: number } | null
}

export type RuleChangeAction = 'pull-request' | 'edit' | 'dismiss'

const STAGES: Record<string, string[]> = {
  waiting: ['proposed', 'gated', 'refused', 'approved'],
  open: ['awaiting-eval', 'evaluating', 'passed'],
}

export type Stage = 'waiting' | 'open' | 'done'
export const stageOf = (c: RuleChange): Stage => (STAGES.waiting.includes(c.status) ? (c.pullRequestNumber ? 'open' : 'waiting')
  : STAGES.open.includes(c.status) ? 'open' : 'done')

export const STAGE_TEXT: Record<Stage, { title: string; color: string }> = {
  waiting: { title: 'Waiting for somebody', color: 'warning' },
  open: { title: 'In a pull request', color: 'active' },
  done: { title: 'Done', color: 'gray' },
}

export const KIND_TEXT: Record<string, string> = {
  'do-not-flag': 'stop raising it when…', example: 'add an example', 'context-note': 'add a note', severity: 'change how serious it is',
    'new-check': 'new check',
}

const STATUS_TEXT: Record<string, string> = {
  gated: 'needs a person', refused: 'the check is locked', 'awaiting-eval': 'test not started', evaluating: 'being tested',
    passed: 'test passed',
  merged: 'merged', rejected: 'dismissed', failed: 'did not work', promoted: 'moved to the team',
}
/** Null for a plain new one: its group already says it waits. */
export const statusText = (c: RuleChange) => STATUS_TEXT[c.status] ?? null

/** Most disputed first, so the check that annoys people most is on top. */
export const byDisputes = (a: RuleChange, b: RuleChange) =>
  (b.dismissed ?? 0) - (a.dismissed ?? 0) || Date.parse(b.createdAt) - Date.parse(a.createdAt)

/** The scope in words: where the change would apply. */
export const scopeText = (c: RuleChange) =>
  c.layerKind === 'org' ? 'every repository'
    : c.layerKind === 'team' ? `the team's ${c.repos.length} repositories`
      : `${c.repo.split('/').pop()}${c.pathGlob ? `, ${c.pathGlob}` : ''}`
