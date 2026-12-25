import type { ReviewFindingDto, ReviewFindingFixCheckDto } from '../../../../api/reviewEngine'

/** GitHub #320: where a finding stands after the fix checks, for the run page's counts and filters. */
export type FixBucket = 'fixed' | 'partly' | 'not-fixed' | 'unconfirmed' | 'unchecked'

export const FIX_BUCKETS: { bucket: FixBucket; label: string; color: string }[] = [
  { bucket: 'fixed', label: 'Fixed', color: 'success' },
  { bucket: 'partly', label: 'Partly fixed', color: 'warning' },
  { bucket: 'not-fixed', label: 'Not fixed', color: 'danger' },
  { bucket: 'unconfirmed', label: 'Unconfirmed', color: 'indigo' },
  { bucket: 'unchecked', label: 'Not checked', color: 'gray' },
]

/**
 * A person's answer wins over the verdict it answered (Confirm fixed, Still present). Fixed and outdated verdicts count as fixed, an
 * unverified one as unconfirmed. A finding no fix check judged is fixed only when its status says so (the anchor rule at merge).
 */
export function fixBucket(f: ReviewFindingDto): FixBucket {
  const check = f.fixCheck
  if (check?.decision === 'fixed') return 'fixed'
  if (check?.decision === 'present') return 'not-fixed'
  switch (check?.verdict) {
    case 'fixed':
    case 'outdated':
      return 'fixed'
    case 'partly':
      return 'partly'
    case 'not-fixed':
    case 'exempted':
      return 'not-fixed'
    case 'unverified':
      return 'unconfirmed'
    default:
      return f.status === 'Fixed' || f.status === 'Outdated' ? 'fixed' : 'unchecked'
  }
}

export function fixCounts(findings: ReviewFindingDto[]): Record<FixBucket, number> {
  const counts: Record<FixBucket, number> = { fixed: 0, partly: 0, 'not-fixed': 0, unconfirmed: 0, unchecked: 0 }
  for (const f of findings) counts[fixBucket(f)]++
  return counts
}

const LEANING: Record<string, string> = {
  fixed: 'looks addressed, not confirmed',
  partly: 'possibly partly fixed, not confirmed',
  'not-fixed': 'probably not fixed',
  outdated: 'possibly outdated, not confirmed',
}

const VERDICT: Record<string, string> = {
  fixed: 'verified fixed',
  partly: 'partly fixed',
  'not-fixed': 'still present',
  outdated: 'outdated',
  unverified: 'not verified',
  untouched: 'no change to its files',
  exempted: 'exempted by configuration, not fixed',
}

/** "looks addressed, not confirmed (p=0.65, below the 0.80 bar)". */
export function fixVerdictText(check: ReviewFindingFixCheckDto): string {
  const said = check.verdict === 'unverified' && check.leaning ? LEANING[check.leaning] : VERDICT[check.verdict]
  if (check.confidence === null) return said
  const bar = check.verdict === 'unverified' ? `, below the ${check.threshold.toFixed(2)} bar` : ''
  return `${said} (p=${check.confidence.toFixed(2)}${bar})`
}
