import type { ReviewDiffCoverageDto } from '../../../api/reviewEngine'

const number = new Intl.NumberFormat('en-US')

const files = (n: number) => (n === 1 ? 'file' : 'files')

/** GitHub #327: "253 changed files: 120 whole in a reviewer's pack, 5 outlined, 128 hunk headers only, 40 opened by a reviewer; ...". */
export function coverageCounts(c: ReviewDiffCoverageDto): string {
  const outlined = c.outlined ?? 0
  let text = `${number.format(c.changed)} changed ${files(c.changed)}: ${number.format(c.whole)} whole in a reviewer's pack, `
    + (outlined > 0 ? `${number.format(outlined)} outlined, ` : '')
    + `${number.format(c.headersOnly)} hunk headers only, ${number.format(c.opened)} opened by a reviewer; `
    + (c.unseen === 0 ? 'every one seen' : `${number.format(c.unseen)} no reviewer saw (${number.format(c.productionUnseen)} production)`)
  if (c.noDiffText > 0) text += `; ${number.format(c.noDiffText)} had no diff text`
  for (const skip of c.skipped) text += `; ${skip.step} did not check ${number.format(skip.files)} ${files(skip.files)} over the cap of ${skip.cap} (${skip.capKey})`
  return text
}

/** GitHub #327: what the shared diff used of its budget, and the pack tier that set it; null for coverage measured before #327. */
export function coverageBudget(c: ReviewDiffCoverageDto): string | null {
  if (c.diffBudgetTokens == null) return null
  let text = `The shared diff used ${number.format(c.diffTokens ?? 0)} of its ${number.format(c.diffBudgetTokens)}-token budget`
  if (c.packTier != null) text += ` (the pack tier for changes of ${number.format(c.packTier)} tokens or more)`
  if (c.changedTokens != null) text += `; the change is about ${number.format(c.changedTokens)} tokens`
  return text + '.'
}

export const formatCount = (n: number) => number.format(n)
