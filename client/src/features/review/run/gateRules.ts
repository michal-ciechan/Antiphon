import { TbArrowsSplit2, TbCircleCheck, TbCircleMinus, TbCircleX, TbRefresh } from 'react-icons/tb'
import type { GateDecision, GateKind, ReviewGateDto, ReviewRunDetailDto } from '../../../api/reviewEngine'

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

export const DECISION_COPY: Record<'default' | 'DisputedFindings' | 'MergeGate', Record<GateDecision, { label: string; description: string }>> = {
  default: {
    Approve: { label: 'Approve', description: 'antiphon/approval → success at the reviewed head. Merge is left to the author.' },
    AnotherRound: { label: 'Another round', description: 'Resets the bot-only counter. The optional steer goes into every reviewer pack.' },
    Close: { label: 'Close run', description: 'Stops reviewing this PR. Open findings stay on the PR.' },
  },
  // GitHub #336: says which side each choice agrees with, and that closing the gate leaves the finding disputed.
  DisputedFindings: {
    Approve: {
      label: 'Agree with the author: dismiss the finding',
      description: "The finding is dismissed with the author's reason (a blocker is cleared), and the reason is recorded for the learn loop.",
    },
    AnotherRound: {
      label: 'Agree with the review: keep the finding open',
      description: 'The finding stays open and is re-checked next round.',
    },
    Close: {
      label: 'Leave undecided: close this gate',
      description: 'The finding stays disputed; Antiphon does not ask about this dispute again.',
    },
  },
  MergeGate: {
    Approve: { label: 'Merge', description: 'Antiphon brings the branch up to date with the base, then merges it by rebase at the approved head.' },
    AnotherRound: { label: 'Another round', description: 'Resets the bot-only counter. The optional steer goes into every reviewer pack.' },
    Close: { label: "Don't merge", description: 'Closes the review. The PR stays open and approved; anyone can still merge it on GitHub.' },
  },
}

/** GitHub #336: the short choices on each finding of a disputed findings gate. */
export const DISPUTE_CHOICE: Record<GateDecision, string> = {
  Approve: 'Dismiss',
  AnotherRound: 'Keep open',
  Close: 'Undecided',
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

export function decisionCopy(kind: GateKind) {
  return kind === 'DisputedFindings' ? DECISION_COPY.DisputedFindings : kind === 'MergeGate' ? DECISION_COPY.MergeGate : DECISION_COPY.default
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

/** How a decided gate looks: by its decision, or by what was ruled on each disputed finding it lists. */
export function decidedGateLook(gate: ReviewGateDto) {
  const ruled = new Set(
    gate.kind === 'DisputedFindings'
      ? (gate.reasonDetails ?? []).flatMap((r) => (r.kind === 'disputed-finding' && r.settled && SETTLED_AS[r.settled] ? [SETTLED_AS[r.settled]] : []))
      : [],
  )
  return decidedLook(ruled.size > 1 ? 'mixed' : ([...ruled][0] ?? gate.decision ?? 'superseded'))
}
