import type { ReviewEvalStatDto } from '../../../api/reviewEvals'

/** GitHub #165: a measure over repeats: the mean, and the range when the repeats differ. */
export function fmtStat(stat: ReviewEvalStatDto, fmt: (v: number) => string): string {
  if (stat.mean == null || stat.n === 0) return '—'
  const range = stat.n > 1 && stat.min != null && stat.max != null && stat.min !== stat.max ? ` (${fmt(stat.min)}–${fmt(stat.max)})` : ''
  return `${fmt(stat.mean)}${range}`
}
