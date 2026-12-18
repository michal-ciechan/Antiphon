import type { ReviewRunChecksDto, ReviewRunSummaryDto } from '../../../api/reviewEngine'
import { shortSha } from '../reviewFormat'

/** GitHub #283: one segment of a row's health badge. */
export interface HealthPart {
  key: 'clean' | 'findings' | 'checks' | 'gate'
  label: string
  color: string
}

/** The open findings that block: open minus those placed below their round's bar and the advice ones. */
export function openAboveBar(run: ReviewRunSummaryDto): number {
  return Math.max(0, run.openFindings - (run.openBelowBar ?? 0) - (run.openAdvice ?? 0))
}

/** The badge's segments, in order: clean, or findings by severity, the checks' state and an open human gate. */
export function healthParts(run: ReviewRunSummaryDto, showHostApproval = true): HealthPart[] {
  const parts: HealthPart[] = []
  if (run.clean) parts.push({ key: 'clean', label: '✅ clean', color: 'success' })
  else if (openAboveBar(run) > 0) {
    const counts = [
      [run.openBlockers ?? 0, 'blocker'],
      [run.openMajors ?? 0, 'major'],
      [run.openMinors ?? 0, 'minor'],
      [run.openNits ?? 0, 'nit'],
    ] as const
    const label = counts.filter(([n]) => n > 0).map(([n, word]) => `${n} ${word}`).join(' · ')
    parts.push({ key: 'findings', label: `${run.openBlockers > 0 ? '❌' : '⚠️'} ${label || `${openAboveBar(run)} open`}`, color: run.openBlockers > 0 ? 'danger' : 'warning' })
  }
  const checks = run.checks
  // GitHub #333: a behind run whose reviewed head could not be read shows the latest head's checks beside it.
  const latest = checks?.unknown && checks.latest ? checks.latest : null
  const segment = checksSegment(latest ?? checks)
  if (latest) {
    const settled = latest.state === 'off' ? 'not waiting for checks' : latest.state === 'none' ? '✅ no checks required' : `✅ CI ${latest.passed}/${latest.total} passed`
    parts.push({ key: 'checks', label: `❔ reviewed head: CI unknown · latest head: ${segment?.label ?? settled}`, color: segment?.color ?? 'success' })
  } else if (segment) parts.push(segment)
  if (run.status === 'AtGate' && run.openGate) {
    const note = run.openGate.hostApproval
    const label = showHostApproval && note && !note.dismissedAt
      ? `👤 GitHub approval by @${note.login}${note.commitSha ? ` at ${shortSha(note.commitSha)}` : ''} · gate open`
      : '👤 needs approval'
    parts.push({ key: 'gate', label, color: 'pink' })
  }
  return parts
}

/** One head's checks as a badge segment: failed, could not be read, or still running; null when settled (passed, none, off). */
function checksSegment(checks: ReviewRunChecksDto | null | undefined): HealthPart | null {
  // GitHub #337: a run the bot approved under WaitForChecks watch says its checks are read after the approval.
  const after = checks?.watching ? ' after approval' : ''
  if (checks?.state === 'failed') {
    const failed = checks.checks.filter((c) => c.state === 'failed').map((c) => c.name)
    return { key: 'checks', label: `🔴 CI failed${checks.watching ? ' (watch)' : ''}: ${failed.slice(0, 2).join(', ')}${failed.length > 2 ? ` +${failed.length - 2}` : ''}`, color: 'danger' }
  }
  if (checks?.unknown) return { key: 'checks', label: '❔ CI unknown', color: 'gray' }
  if (checks?.state === 'pending') return { key: 'checks', label: `⏳ CI running${after} (${checks.passed}/${checks.total})`, color: 'cyan' }
  return null
}
