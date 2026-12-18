import type { GateKind, ReviewGateDto, ReviewOpenGateDto, ReviewRunPauseDto, ReviewRunSummaryDto } from '../../../api/reviewEngine'
import { FINISHED_STATUSES } from '../runs/runFilters'

/** The server's limit on a pause reason. */
export const MAX_PAUSE_REASON = 500

/** CARD-2540 (GitHub #297): a live run on a pull request that still takes rounds can have its automatic rounds paused. */
export function canPause(run: ReviewRunSummaryDto): boolean {
  return run.subject.prNumber !== null && !run.dryRun && !FINISHED_STATUSES.includes(run.status)
}

/** GitHub #297: "Tue 17 Dec, 09:00" in the viewer's time zone, for an auto-resume time. */
export function fmtUntil(iso: string): string {
  return new Date(iso).toLocaleString('en-GB', { weekday: 'short', day: 'numeric', month: 'short', hour: '2-digit', minute: '2-digit' })
}

/** CARD-2540 (GitHub #297): "Auto re-review paused by bob · pairing on it · until Tue 17 Dec, 09:00". */
export function pausedText(paused: ReviewRunPauseDto): string {
  return `Auto re-review paused by ${paused.by}${paused.reason ? ` · ${paused.reason}` : ''}${paused.until ? ` · until ${fmtUntil(paused.until)}` : ''}`
}

const isHumanGate = (kind: GateKind) => kind === 'ReviewGate' || kind === 'ApprovalGate'

export type GateRoundRights = Pick<ReviewOpenGateDto, 'id' | 'allowedDecisions' | 'viewerCanDecide' | 'viewerCannotDecideReason'>

export function summaryHumanGate(run: ReviewRunSummaryDto): ReviewOpenGateDto | null {
  return run.openGate && isHumanGate(run.openGate.kind) ? run.openGate : null
}

/**
 * GitHub #310: the open human gate (a review or approval gate) that a person's round request decides as Another round, as them; null when
 * the run waits at none.
 */
export function openHumanGate(gates: readonly ReviewGateDto[] | null | undefined): ReviewGateDto | null {
  return gates?.find((g) => g.status !== 'Done' && isHumanGate(g.kind)) ?? null
}

/** GitHub #310: why the viewer cannot review the latest changes at `gate` (they cannot decide it); null when they can, or there is no gate. */
export function gateRoundRefusal(gate: GateRoundRights | null): string | null {
  if (!gate) return null
  if (!gate.allowedDecisions || gate.viewerCanDecide == null) return 'Gate permissions are unavailable. Open the gate to see your options.'
  if (!gate.allowedDecisions.includes('AnotherRound')) return 'The gate does not offer Another round; decide it on the gate.'
  if (!gate.viewerCanDecide)
    return `Waiting for a person to decide the gate; you can't decide it${gate.viewerCannotDecideReason ? ` (${gate.viewerCannotDecideReason})` : ''}.`
  return null
}

/** GitHub #297: "3 new commits since the last review", or the plain text when the count is not known. */
export function newCommitsText(run: Pick<ReviewRunSummaryDto, 'behindCommits'>): string {
  const n = run.behindCommits
  return n ? `${n} new commit${n === 1 ? '' : 's'} since the last review` : 'New commits since the last review'
}

/** GitHub #297: an auto-resume choice on the pause form: a label and the time it resumes (null: no auto-resume). */
export interface UntilChoice {
  value: string
  label: string
  until: string | null
}

/**
 * GitHub #297: the pause form's auto-resume choices, from `nowMs`: none, in 1 or 4 hours, tomorrow 09:00 and next Monday 09:00 (local
 * time). The server takes any time up to 30 days ahead.
 */
export function untilChoices(nowMs: number): UntilChoice[] {
  const at = (date: Date) => date.toISOString()
  const nineAm = (days: number) => {
    const d = new Date(nowMs)
    d.setDate(d.getDate() + days)
    d.setHours(9, 0, 0, 0)
    return d
  }
  const toMonday = ((8 - new Date(nowMs).getDay()) % 7) || 7
  return [
    { value: 'never', label: 'No, until someone resumes it', until: null },
    { value: '1h', label: 'In 1 hour', until: at(new Date(nowMs + 3_600_000)) },
    { value: '4h', label: 'In 4 hours', until: at(new Date(nowMs + 4 * 3_600_000)) },
    { value: 'tomorrow', label: 'Tomorrow at 09:00', until: at(nineAm(1)) },
    { value: 'monday', label: 'Next Monday at 09:00', until: at(nineAm(toMonday)) },
  ]
}
