import { TbArrowsSplit2, TbCircleCheck, TbCircleMinus, TbCircleX, TbRefresh } from 'react-icons/tb'
import type { GateDecision, ReviewGateDto, ReviewRunDetailDto } from '../../../api/reviewEngine'

/**
 * Why the viewer cannot decide this gate, or null when they can. The server computes it for the
 * current viewer (`viewerCanDecide` and `viewerCannotDecideReason`, contract v0.1) and refuses a
 * decision with the same reason, so the client never works it out itself.
 */
export function viewerBlockReason(gate: ReviewGateDto): string | null {
  if (gate.viewerCanDecide) return null
  return gate.viewerCannotDecideReason ?? "You can't decide this gate."
}

const DECISION_ORDER: GateDecision[] = ['Approve', 'AnotherRound', 'Close']

/** The decisions this gate offers (`allowedDecisions`), in display order. */
export function gateDecisions(gate: ReviewGateDto): GateDecision[] {
  return DECISION_ORDER.filter((d) => gate.allowedDecisions.includes(d))
}

/** The most recently decided gate, for "last decision" when none is open. */
export function lastDecidedGate(run: ReviewRunDetailDto): ReviewGateDto | undefined {
  return run.gates
    .filter((g) => g.status === 'Done' && g.decidedAt)
    .sort((a, b) => Date.parse(b.decidedAt!) - Date.parse(a.decidedAt!))[0]
}

export function openGate(run: ReviewRunDetailDto): ReviewGateDto | undefined {
  const open = run.gates.filter((g) => g.status !== 'Done')
  // a gate the run is parked on comes before a pre-assigned one or an escalated dispute
  return open.find((g) => g.kind === 'ReviewGate' || g.kind === 'ApprovalGate' || g.kind === 'MergeGate') ?? open[0]
}

/**
 * GitHub #336: how a listed finding was settled, as a phrase: a status it moved to elsewhere ("dismissed"), or the decision taken on
 * it on the gate ("dismissed on this gate"). Null while it waits for a decision.
 */
export function settledPhrase(settled: string | null | undefined): string | null {
  switch (settled) {
    case null:
    case undefined:
    case '':
      return null
    case 'upheld':
      return 'dismissed on this gate (agreed with the author)'
    case 'kept':
      return 'kept open on this gate (agreed with the review)'
    case 'closed':
      return 'left disputed (gate closed undecided)'
    case 'willfix':
      return 'will fix'
    default:
      return settled
  }
}

/** What a decision looks like once taken: only an approval gets the green tick. */
export function decidedLook(outcome: GateDecision | 'mixed' | 'superseded' | null | undefined) {
  switch (outcome) {
    case 'Approve': return { icon: TbCircleCheck, color: 'success' }
    case 'AnotherRound': return { icon: TbRefresh, color: 'warning' }
    case 'Close': return { icon: TbCircleX, color: 'gray' }
    case 'mixed': return { icon: TbArrowsSplit2, color: 'active' }
    default: return { icon: TbCircleMinus, color: 'gray' }
  }
}

const SETTLED_AS: Record<string, GateDecision> = { upheld: 'Approve', kept: 'AnotherRound', closed: 'Close' }

/**
 * What a decided gate came to: its decision, or for disputes what was ruled on each finding it lists ('mixed' when they differ), or
 * 'superseded' when it closed because there was nothing left to decide. The rulings win over a stored decision that disagrees.
 */
export function decidedAs(gate: ReviewGateDto): GateDecision | 'mixed' | 'superseded' {
  const ruled = new Set(
    gate.kind === 'DisputedFindings'
      ? (gate.reasonDetails ?? []).flatMap((r) => (r.kind === 'disputed-finding' && r.settled && SETTLED_AS[r.settled] ? [SETTLED_AS[r.settled]] : []))
      : [],
  )
  return ruled.size > 1 ? 'mixed' : ([...ruled][0] ?? gate.decision ?? 'superseded')
}

export const decidedGateLook = (gate: ReviewGateDto) => decidedLook(decidedAs(gate))

/** The same in words. A push also supersedes a gate, which is not the same as every finding on it being settled. */
export function decidedLabel(gate: ReviewGateDto): string {
  const outcome = decidedAs(gate)
  if (outcome === 'mixed') return 'Settled finding by finding'
  if (outcome === 'superseded') {
    return gate.reasons.includes('superseded: every disputed finding on it was settled') ? 'Every finding was settled elsewhere'
      : gate.reasons.some((r) => r.startsWith('superseded:')) ? 'Superseded' : 'Settled without a decision'
  }
  const words: Record<GateDecision, string> = gate.kind === 'DisputedFindings'
    ? { Approve: 'The author was right', AnotherRound: 'Antiphon was right', Close: 'Left undecided' }
    : { Approve: gate.kind === 'MergeGate' ? 'Merge approved' : 'Approved', AnotherRound: 'Sent back', Close: gate.kind === 'MergeGate' ? 'Not merged' : 'Closed' }
  return words[outcome]
}
