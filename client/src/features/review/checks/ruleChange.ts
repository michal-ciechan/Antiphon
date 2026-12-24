/** One person's answer to a finding, behind a suggested change. The server leaves out what it does not know. */
export interface RuleChangeDispute {
  repo: string
  prNumber?: number | null
  findingKey: string
  title?: string | null
  login: string
  name?: string | null
  /** What the person said, short. */
  said?: string | null
  /** `person`: the finding was dropped. `antiphon`: it stood. Nothing: not settled. */
  won?: 'person' | 'antiphon' | null
  threadUrl?: string | null
  at: string
}

/** The test on old reviews, in the numbers a reader needs. */
export interface RuleChangeReplay {
  /** False alarms the rules raise today, how many of them are gone with the change, and new ones it raises. */
  falseAlarms: number
  falseAlarmsGone: number
  falseAlarmsNew: number
  /** Real problems in the old reviews (not known for older tests), and how many of them the change misses. */
  real?: number | null
  realLost: number
  /** The reviews the change came from, and how many of them go right with it. */
  cases: number
  casesFixed: number
}

/** A suggested change to a check: one of `GET /api/review-learn/changes`. */
export interface RuleChange {
  id: string
  /** `ReviewLearnStatuses` */
  status: string
  /** `ReviewLearnKinds` */
  kind: string
  repo: string
  repos: string[]
  layerKind: string
  checkId?: string | null
  checkTitle?: string | null
  pathGlob?: string | null
  filePath?: string | null
  summary?: string | null
  why?: string | null
  /** The whole file with the change, not a diff. */
  patchText?: string | null
  pullRequestNumber?: number | null
  pullRequestUrl?: string | null
  layerRepo?: string | null
  problem?: string | null
  createdAt: string
  /** Nothing else moves it on. */
  needsPerson: boolean
  mayApprove: boolean
  mayOpenPullRequest: boolean
  mayEdit: boolean
  mayDismiss: boolean
  /** In the last 90 days, how often the check was raised where the change applies and how often a person dismissed it. */
  raised: number
  dismissed: number
  disputes: RuleChangeDispute[]
  replay?: RuleChangeReplay | null
  mergedAt?: string | null
  /** Nothing when Antiphon merged it by itself. */
  mergedBy?: string | null
  /** The check's findings in the 30 days before the merge, and since. */
  before?: Outcome | null
  since?: Outcome | null
}

/** One week of findings, over every check: how many were raised and how many people dismissed. */
export interface DismissedWeek extends Outcome {
  start: string
}

export interface RuleChangeList {
  changes: RuleChange[]
  /** `changes` holds the newest ones only when there are more. */
  total: number
  weeks: DismissedWeek[]
  mayDecide: boolean
}

export interface Outcome {
  raised: number
  dismissed: number
}

export type RuleChangeAction = 'approve' | 'pull-request' | 'edit' | 'dismiss'

export type Stage = 'needs-you' | 'antiphon' | 'merged' | 'unused'
const DONE: Record<string, Stage> = { merged: 'merged', rejected: 'unused', failed: 'unused', promoted: 'unused' }
export const stageOf = (c: RuleChange): Stage => DONE[c.status] ?? (c.needsPerson ? 'needs-you' : 'antiphon')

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
export const statusText = (c: RuleChange) =>
  c.status === 'gated' && !c.pullRequestNumber ? 'Antiphon is not sure'
    : c.status === 'approved' && c.needsPerson ? 'approved, not merged'
      : c.needsPerson && c.status !== 'refused' ? 'ready to approve'
        : STATUS_TEXT[c.status] ?? null

/** The kinds whose file only adds a text to a prompt. Its header (where it comes from) is not for a reader, and an edit keeps it. */
const ADDS_TEXT = ['do-not-flag', 'example', 'context-note']
export function splitPatch(c: RuleChange): { head: string; body: string } {
  const text = c.patchText ?? ''
  const head = ADDS_TEXT.includes(c.kind) ? /^---\n[\s\S]*?\n---\n/.exec(text)?.[0] ?? '' : ''
  return { head, body: text.slice(head.length) }
}

/** The file as a diff to read: what is added in green, a changed settings file as it will be. */
export function patchHunk(c: RuleChange): string {
  const lines = splitPatch(c).body.replace(/\n$/, '').split('\n')
  const place = /^@append (.+)$/.exec(lines[0])?.[1]
  const added = place ? lines.slice(1) : lines
  if (c.kind === 'severity') return [`@@ -1,${added.length} +1,${added.length} @@`, ...added.map((l) => ` ${l}`)].join('\n')
  return [`@@ -0,0 +1,${added.length} @@${place ? ` added to “${place}”` : ''}`, ...added.map((l) => `+${l}`)].join('\n')
}

/** Most disputed first, so the check that annoys people most is on top. */
export const byDisputes = (a: RuleChange, b: RuleChange) =>
  b.dismissed - a.dismissed || Date.parse(b.createdAt) - Date.parse(a.createdAt)

/** The scope in words: where the change would apply. */
export const scopeText = (c: RuleChange) =>
  c.layerKind === 'org' ? 'every repository'
    : c.layerKind === 'team' ? `the team's ${c.repos.length} repositories`
      : `${c.repo.split('/').pop()}${c.pathGlob ? `, ${c.pathGlob}` : ''}`
