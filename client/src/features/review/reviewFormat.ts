import type { CodeOwnerDto, NodeExecutionDto, QueueItemStatus, ReviewIterationTrigger, ReviewSubjectDto, SlaState } from '../../api/reviewEngine'
import { prLabel } from '../../shared/prLinks'

/**
 * The one cost formatter (design §15, D-20). Under $1: rounded cents ("5¢", "<1¢" for a non-zero
 * amount under half a cent). $1 or more: rounded whole dollars ("$4"). No decimals.
 */
export function fmtCost(usd: number): string {
  const sign = usd < 0 ? '−' : ''
  const v = Math.abs(usd)
  if (v === 0) return '0¢'
  const cents = Math.round(v * 100)
  if (cents === 0) return `${sign}<1¢`
  if (cents < 100) return `${sign}${cents}¢`
  return `${sign}$${Math.round(v).toLocaleString('en-US')}`
}

/** `fmtCost` with "≈" when the total includes an API-equivalent estimate (seat models). */
export function fmtCostTotal(usd: number, estimateUsd: number): string {
  return `${estimateUsd > 0 ? '≈' : ''}${fmtCost(usd)}`
}

/** The exact amount, for tooltips. */
export function fmtCostExact(usd: number): string {
  return `$${usd.toFixed(usd < 1 ? 4 : 2)}`
}

export function fmtTokens(n: number): string {
  if (n >= 1_000_000) return `${(n / 1_000_000).toFixed(2)}M`
  if (n >= 1000) return `${(n / 1000).toFixed(n >= 100_000 ? 0 : 1)}k`
  return String(n)
}

/** "12s ago", "5m ago", "3h ago", "yesterday", "4d ago". */
export function fmtAgo(iso: string | null, nowMs: number): string {
  if (!iso) return '—'
  const s = Math.max(0, Math.round((nowMs - Date.parse(iso)) / 1000))
  if (s < 60) return `${s}s ago`
  const m = Math.round(s / 60)
  if (m < 60) return `${m}m ago`
  const h = Math.round(m / 60)
  if (h < 24) return `${h}h ago`
  const d = Math.round(h / 24)
  return d === 1 ? 'yesterday' : `${d}d ago`
}

/** Working minutes as "45 wm" or "3.6 wh". */
export function fmtWorkingMinutes(minutes: number): string {
  if (minutes < 60) return `${Math.round(minutes)} wm`
  const h = minutes / 60
  return `${h.toFixed(h < 10 ? 1 : 0)} wh`
}

/** GitHub #287: whether a gate's status says more than its assignee chip ("Unassigned", or the person) already does. */
export function gateStatusAddsInfo(status: QueueItemStatus, assigneeLogin: string | null): boolean {
  if (status === 'Unassigned') return assigneeLogin !== null
  if (status === 'Assigned') return assigneeLogin === null
  return true
}

/** GitHub #287: working time in short units for narrow cells: 28m, 1.5h, 8h, 21h (the tooltip says it is working time). */
export function fmtWorkingShort(minutes: number): string {
  const m = Math.max(0, Math.round(minutes))
  if (m < 60) return `${m}m`
  const h = m / 60
  return h < 10 ? `${Number(h.toFixed(1))}h` : `${Math.round(h)}h`
}

/** GitHub #287: working time in words, for tooltips: "1 working hour", "21 working hours", "28 working minutes". */
export function fmtWorkingLong(minutes: number): string {
  const m = Math.max(0, Math.round(minutes))
  if (m < 60) return `${m} working minute${m === 1 ? '' : 's'}`
  const h = Number((m / 60).toFixed(m < 600 ? 1 : 0))
  return `${h} working hour${h === 1 ? '' : 's'}`
}

/** The words for an GitHub #287 SLA cell's tooltip: age and SLA in working time, and by how much a breached one is over. */
export function slaTooltip(ageMinutes: number, slaMinutes: number, state: SlaState, ratio: number | null): string {
  const against = slaMinutes > 0 ? ` against an SLA of ${fmtWorkingLong(slaMinutes)}` : ''
  const how =
    state === 'Breached' && slaMinutes > 0
      ? `, breached by ${fmtWorkingShort(ageMinutes - slaMinutes)}`
      : ratio !== null
        ? ` (${Math.round(ratio * 100)}%${state === 'Warn' ? ', near the limit' : ''})`
        : ''
  return `${fmtWorkingLong(ageMinutes)}${against}${how}. Weekends and out-of-hours don't count.`
}

export function fmtDuration(startedAt: string | null, completedAt: string | null, nowMs: number): string {
  if (!startedAt) return '—'
  const ms = (completedAt ? Date.parse(completedAt) : nowMs) - Date.parse(startedAt)
  const s = Math.max(0, Math.round(ms / 1000))
  if (s < 60) return `${s}s`
  const m = Math.round(s / 60)
  if (m < 120) return `${m}m`
  return `${(m / 60).toFixed(1)}h`
}

/** "payments-api#612" — the repo without its owner, as the tables show it. */
/** `name#12` as text; GitHub #286: on screen, a reference is the PrRef component (a link to the pull request). */
export function prRef(subject: Pick<ReviewSubjectDto, 'repo' | 'prNumber'>): string {
  return prLabel(subject.repo, subject.prNumber)
}

export function shortSha(sha: string): string {
  return sha.slice(0, 7)
}

/** Actual (metered API calls) and estimate (seat API-equivalent, not billed), in dollars. */
export interface CostSplit {
  actual: number
  estimate: number
  /** GitHub #279: the part of the total that superseded reviewer calls spent (already in actual/estimate) */
  superseded?: number
}

/** The split a run summary carries (`costActualUsd` / `costEstimatedUsd`, contract v0.1; `costSupersededUsd`, GitHub #279). */
export function runCostSplit(run: { costActualUsd: number; costEstimatedUsd: number; costSupersededUsd?: number }): CostSplit {
  return { actual: run.costActualUsd, estimate: run.costEstimatedUsd, superseded: run.costSupersededUsd ?? 0 }
}

/**
 * Actual (metered HTTP) versus API-equivalent estimate (seats), from the executions' transports.
 * For a slice of a run (one iteration, one step); a whole run uses `runCostSplit`.
 */
export function costSplit(nodes: NodeExecutionDto[]): CostSplit {
  let actual = 0
  let estimate = 0
  for (const n of nodes) {
    if (n.transport === 'Http') actual += n.costUsd
    else estimate += n.costUsd
  }
  return { actual, estimate }
}

export function personLabel(login: string | null, displayName?: string | null): string {
  if (!login) return 'Unassigned'
  return displayName ?? `@${login}`
}

/**
 * A bot or service account: a GitHub App login ("x[bot]"), a login with a "bot" word ("bot-account", "ci-bot"),
 * a delegate, or the release train. Such a code owner can't approve for a team (GitHub #287).
 */
// GitHub #289: shared with the people avatars (a service login shows a robot unless an icon was chosen).
export { isServiceLogin } from '../../shared/people/avatars'

/**
 * A team name as an identity (CARD-2532): trimmed, without a leading "@", lower case, each run of whitespace as "-"
 * (a GitHub team slug is its name lower-cased with spaces as "-"), so "Payments Core" is "payments-core".
 */
export function teamIdentity(s: string): string {
  return s.trim().replace(/^@/, '').toLowerCase().replace(/\s+/g, '-')
}

/**
 * Two team names name the same team (CARD-2532): equal identities, or a bare slug against an org-qualified
 * "org/slug" with that last segment. Mirrors the server's ReviewRunQuery.SameTeam. A blank identity ("", "   ", "@")
 * names no team and matches nothing (CARD-2631: two users with blank team ids are never teammates).
 */
export function sameTeam(a: string, b: string): boolean {
  const x = teamIdentity(a)
  const y = teamIdentity(b)
  if (!x || !y) return false
  if (x === y) return true
  if (!x.includes('/') && y.endsWith('/' + x)) return true
  return !y.includes('/') && x.endsWith('/' + y)
}

/** A code owner as CODEOWNERS writes it: a team by name, a user as "@login". */
export function ownerLabel(owner: CodeOwnerDto): string {
  return owner.kind === 'User' ? `@${owner.name}` : owner.name
}

/**
 * SLA pressure from the queue item's working-time age and its team's SLA: Warn from 75%, Breached
 * at 100%. Falls back to the server's `slaState` when the SLA is unknown (0).
 */
export function slaPressure(ageWorkingMinutes: number, slaWorkingMinutes: number, fallback: SlaState): { ratio: number | null; state: SlaState } {
  if (!(slaWorkingMinutes > 0)) return { ratio: null, state: fallback }
  const ratio = ageWorkingMinutes / slaWorkingMinutes
  return { ratio, state: ratio >= 1 ? 'Breached' : ratio >= 0.75 ? 'Warn' : 'Ok' }
}

const TRIGGER_LABEL: Record<string, string> = {
  opened: 'PR opened',
  manual: 'manual intake',
  push: 'push',
  recheck: 'recheck',
  'another-round': 'another round',
  'base-moved': 'base moved',
}

/** What started an iteration, for people; `comment:<id>` is a PR comment command; unknown triggers show as sent. */
export function triggerLabel(trigger: ReviewIterationTrigger): string {
  if (trigger.startsWith('comment:')) return 'PR comment'
  return TRIGGER_LABEL[trigger] ?? trigger
}

/** "1f20c9e..8d3e012", or "—" before intake pins the SHAs. */
export function shaRange(baseSha: string | null, headSha: string | null): string {
  if (!headSha) return '—'
  return `${baseSha ? shortSha(baseSha) : '?'}..${shortSha(headSha)}`
}
