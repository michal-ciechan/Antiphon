import type { GateReasonDto } from '../../../api/reviewEngine'

/**
 * Named gateReasonsOf.ts, not gateReasons.ts: next to GateReasons.tsx that name collides on a case-insensitive file system,
 * and Vite (which tries .ts before .tsx) then resolved './GateReasons' to this file on Windows.
 *
 * GitHub #227: the reasons to show for a gate or approval: the structured ones when the server sent them, else the text reasons
 * (whose check ids are still found by pattern, without a title).
 */
export function gateReasonsOf(reasons: readonly string[] | undefined, details?: readonly GateReasonDto[] | null): GateReasonDto[] {
  if (details && details.length > 0) return [...details]
  return (reasons ?? []).map((text) => ({ kind: 'text', text }))
}
