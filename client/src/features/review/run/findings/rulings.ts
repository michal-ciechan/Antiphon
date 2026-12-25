import type {
  FindingAction, GateDecision, GateDecisionRequest, ReasonCategory, ReviewFindingDto, ReviewGateDto, RunFindingResponse,
} from '../../../../api/reviewEngine'
import { REASON_META } from '../../reviewMeta'

/** The decider's answer on one finding, kept on the page until they send the whole decision. */
export interface Ruling {
  verdict: 'fix' | 'drop'
  /** Why it was let go. A blocker needs one. */
  reason?: ReasonCategory
  text?: string
}

export type Rulings = Record<string, Ruling | undefined>

/** One finding's ruling and how to change it; absent when the viewer does not decide this review. */
export interface RowRuling {
  value: Ruling | undefined
  set: (ruling: Ruling | undefined) => void
}

const UNSETTLED = ['Open', 'Disputed', 'WillFix']
export const isUnsettled = (f: ReviewFindingDto) => UNSETTLED.includes(f.status)
/** Its severity. Letting one go takes its own answer, "not a blocker". */
export const isBlocker = (f: ReviewFindingDto) => f.severity === 'Blocker'
/** Stops the merge while it is open. The server decides; severity stands in where it did not say. */
export const isBlocking = (f: ReviewFindingDto) => f.blocksMerge ?? isBlocker(f)

export interface RulingSummary {
  fix: ReviewFindingDto[]
  drop: ReviewFindingDto[]
  /** Must be ruled on before the review can be approved. */
  missing: ReviewFindingDto[]
  /** Not ruled on, and does not have to be. */
  left: ReviewFindingDto[]
}

/** `all`: every open one needs a ruling (a decision about disputes). Otherwise only what stops the merge does, disputed or not. */
export function summarise(findings: ReviewFindingDto[], rulings: Rulings, all = false): RulingSummary {
  const out: RulingSummary = { fix: [], drop: [], missing: [], left: [] }
  for (const f of findings) {
    const verdict = rulings[f.id]?.verdict
    if (verdict) out[verdict].push(f)
    else if (isUnsettled(f) && (all || isBlocking(f))) out.missing.push(f)
    else if (isUnsettled(f)) out.left.push(f)
  }
  return out
}

/** Why Approve cannot be pressed yet, or null. */
export function approveProblem(s: RulingSummary): string | null {
  const keys = (list: ReviewFindingDto[]) => list.map((f) => f.key).join(', ')
  if (s.fix.length > 0) return `You asked for ${keys(s.fix)} to be fixed.`
  if (s.missing.length > 0) return `Rule on ${keys(s.missing)} first.`
  return null
}

/** The replies that record what was let go, each with its reason. `listed` disputes are settled by the decision itself. */
export function dropResponses(findings: ReviewFindingDto[], rulings: Rulings, listed: ReadonlySet<string>): RunFindingResponse[] {
  return findings.flatMap((f) => {
    const r = rulings[f.id]
    if (r?.verdict !== 'drop' || listed.has(f.key)) return []
    const reasonCategory = r.reason ?? 'AcceptedRisk'
    const action: FindingAction = isBlocker(f) ? 'NotABlocker' : 'Dismiss'
    const text = r.text?.trim() || `${REASON_META[reasonCategory].label}.`
    return [{ findingId: f.id, action, reasonCategory, text, ...(action === 'Dismiss' ? { scope: 'Instance' as const } : {}) }]
  })
}

/** The disputes a disputed-findings decision settles, by key. */
export function listedDisputes(gate: ReviewGateDto, findings: ReviewFindingDto[]): Set<string> {
  if (gate.kind !== 'DisputedFindings') return new Set()
  const named = (gate.reasonDetails ?? []).filter((r) => r.kind === 'disputed-finding' && r.findingKey)
  const listed = new Set(named.filter((r) => !r.settled).map((r) => r.findingKey))
  return new Set(findings.filter((f) => f.status === 'Disputed' && (named.length === 0 || listed.has(f.key))).map((f) => f.key))
}

export function gateRequest(decision: GateDecision, note: string, findings: ReviewFindingDto[], rulings: Rulings,
  listed: ReadonlySet<string>): GateDecisionRequest {
  const perFinding: Record<string, GateDecision> = {}
  for (const f of findings) {
    const verdict = rulings[f.id]?.verdict
    if (listed.has(f.key) && verdict) perFinding[f.key] = verdict === 'drop' ? 'Approve' : 'AnotherRound'
  }
  if (decision !== 'Close' && Object.keys(perFinding).length > 0) return { decision, findings: perFinding }
  if (decision !== 'AnotherRound') return { decision }
  const fix = findings.filter((f) => rulings[f.id]?.verdict === 'fix').map((f) => f.key)
  const steerPrompt = [fix.length > 0 ? `Must be fixed: ${fix.join(', ')}.` : '', note.trim()].filter(Boolean).join(' ')
  return steerPrompt ? { decision, steerPrompt } : { decision }
}
