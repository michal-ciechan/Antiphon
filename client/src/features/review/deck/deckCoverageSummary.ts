import type { DeckDiffFile } from './deckApi'

/** GitHub #311: how a deck call's `deck.diff` covered the pull request's files, as a reader asks it: in full, in part, not at all. */
export interface DeckCoverageSummary {
  total: number
  full: DeckDiffFile[]
  part: DeckDiffFile[]
  none: DeckDiffFile[]
}

export function deckCoverage(files: readonly DeckDiffFile[] | null | undefined): DeckCoverageSummary | null {
  if (!files?.length) return null
  return {
    total: files.length,
    full: files.filter((f) => f.state === 'full'),
    part: files.filter((f) => f.state === 'headers' || f.state === 'summarised'),
    none: files.filter((f) => f.state === 'noText'),
  }
}

/** "Partial diff: 3 of 15 files in full", or null when the call saw every file in full (or nothing was recorded). */
export function deckCoverageLabel(summary: DeckCoverageSummary | null): string | null {
  if (!summary || summary.full.length === summary.total) return null
  return `Partial diff: ${summary.full.length} of ${summary.total} files in full`
}
