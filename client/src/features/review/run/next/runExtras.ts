import type { ReviewRunDetailDto } from '../../../../api/reviewEngine'

/** One line of "What it does", written by a model. A line without a source is not shown. */
export interface AboutLine {
  text: string
  /** What the line was read from: a file at the reviewed commit, or the pull request's own words. */
  source: { label: string; url: string }
}

/** What the "Since you were here" and live-review suggestions would need from the server. Only the story seed sends these. */
export interface RunExtras {
  /** When the viewer last had this review open; null the first time. */
  viewerLastOpenedAt?: string | null
  about?: AboutLine[]
  /** How long a round usually takes in this repository. */
  usualRoundSeconds?: number | null
}

export const extrasOf = (run: ReviewRunDetailDto): RunExtras => run as ReviewRunDetailDto & RunExtras
