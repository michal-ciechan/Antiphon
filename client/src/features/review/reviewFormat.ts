import type { CodeOwnerDto, NodeExecutionDto, ReviewIterationTrigger, ReviewSubjectDto, SlaState } from '../../api/reviewEngine'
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
 * A bot or service account. Such a code owner can't approve for a team (GitHub #287). Since Review 7e81278e D-4 (CARD-2517) this
 * is the avatar's rule itself (`name[bot]`, a "bot" word, `svc-*`, a delegate, the release train), which the server's
 * `PersonProfiles.IsServiceAccount` also follows; `shared/people/serviceLoginCases.json` holds the cases both sides test.
 */
export { isServiceLogin } from '../../shared/people/avatarIdentity'

/** A team key or owner label compared case-insensitively, without a leading "@" (GitHub #287). */
export function sameOwnerKey(a: string, b: string): boolean {
  const norm = (s: string) => s.replace(/^@/, '').toLowerCase()
  return norm(a) === norm(b)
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
