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
  /** Not sent yet: today only the time of the last update and a sentence that names who approved. `mergedBy` is null when Antiphon did it. */
  mergedAt?: string | null
  mergedBy?: string | null
  /** Not sent yet: the check's findings in the 30 days before the merge, and since. */
  before?: Outcome
  since?: Outcome
}

export interface Outcome {
  raised: number
  dismissed: number
}

export type RuleChangeAction = 'approve' | 'pull-request' | 'edit' | 'dismiss'

export type Stage = 'needs-you' | 'antiphon' | 'merged' | 'unused'
const STAGES: Record<string, Stage> = {
  gated: 'needs-you', refused: 'needs-you', merged: 'merged', rejected: 'unused', failed: 'unused', promoted: 'unused',
}
/** Everything else moves by itself: proposed, being tested, waiting for its pull request. */
export const stageOf = (c: RuleChange): Stage => STAGES[c.status] ?? 'antiphon'

export const STAGE_TEXT: Record<Stage, { title: string; color: string }> = {
  'needs-you': { title: 'Needs you', color: 'warning' },
  antiphon: { title: 'Antiphon is on it', color: 'active' },
  merged: { title: 'Merged', color: 'success' },
  unused: { title: 'Not used', color: 'gray' },
}

/** The last step it reached: 0 suggested, 1 tested, 2 in a pull request, 3 merged. */
export const reached = (c: RuleChange) => (c.status === 'merged' ? 3 : c.pullRequestNumber ? 2 : c.replay ? 1 : 0)

const share = (o: Outcome) => o.dismissed / o.raised
/** What happened to the check since. Under 5 findings on either side says nothing yet. */
export function effectOf(c: RuleChange): 'better' | 'worse' | 'same' | 'early' {
  if (!c.before || !c.since || c.before.raised < 5 || c.since.raised < 5) return 'early'
  const moved = share(c.since) - share(c.before)
  return moved <= -0.05 ? 'better' : moved >= 0.05 ? 'worse' : 'same'
}
export const percent = (o: Outcome) => (o.raised === 0 ? '–' : `${Math.round(share(o) * 100)}%`)

export const KIND_TEXT: Record<string, string> = {
  'do-not-flag': 'stop raising it when…', example: 'add an example', 'context-note': 'add a note', severity: 'change how serious it is',
    'new-check': 'new check',
}

const STATUS_TEXT: Record<string, string> = {
  proposed: 'waits for its test', gated: 'ready to approve', refused: 'the check is locked', 'awaiting-eval': 'waits for its test',
  evaluating: 'being tested', passed: 'test passed', approved: 'approved', rejected: 'dismissed', failed: 'did not work', promoted: 'moved to the team',
}
export const statusText = (c: RuleChange) => (c.status === 'gated' && !c.pullRequestNumber ? 'Antiphon is not sure' : STATUS_TEXT[c.status] ?? null)

/** Most disputed first, so the check that annoys people most is on top. */
export const byDisputes = (a: RuleChange, b: RuleChange) =>
  (b.dismissed ?? 0) - (a.dismissed ?? 0) || Date.parse(b.createdAt) - Date.parse(a.createdAt)

/** The scope in words: where the change would apply. */
export const scopeText = (c: RuleChange) =>
  c.layerKind === 'org' ? 'every repository'
    : c.layerKind === 'team' ? `the team's ${c.repos.length} repositories`
      : `${c.repo.split('/').pop()}${c.pathGlob ? `, ${c.pathGlob}` : ''}`
