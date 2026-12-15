import type { ReviewRunSummaryDto } from '../../../api/reviewEngine'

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
export function healthParts(run: ReviewRunSummaryDto): HealthPart[] {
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
  if (checks?.state === 'failed') {
    const failed = checks.checks.filter((c) => c.state === 'failed').map((c) => c.name)
    parts.push({ key: 'checks', label: `🔴 CI failed: ${failed.slice(0, 2).join(', ')}${failed.length > 2 ? ` +${failed.length - 2}` : ''}`, color: 'danger' })
  } else if (checks?.state === 'pending') parts.push({ key: 'checks', label: `⏳ CI running (${checks.passed}/${checks.total})`, color: 'cyan' })
  if (run.status === 'AtGate' && run.openGate) parts.push({ key: 'gate', label: '👤 needs approval', color: 'pink' })
  return parts
}
