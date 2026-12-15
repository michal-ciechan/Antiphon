import { Text } from '@mantine/core'
import type { ReviewHost, ReviewRunStatus } from '../../../api/reviewEngine'
import { prRef } from '../reviewFormat'

/** GitHub #286: what a `repo#number` reference needs to link to its pull request (or, with no PR, to the commit range). */
export interface PrRefTarget {
  /** owner/name (a bare name when the owner is unknown) */
  repo: string
  prNumber: number | null
  url?: string | null
  host?: ReviewHost | null
  title?: string | null
  authorLogin?: string | null
  baseRef?: string | null
  headRef?: string | null
  baseSha?: string | null
  headSha?: string | null
  isDraft?: boolean
}

export function prUrlOf(_pr: PrRefTarget): string | null {
  return null
}

export function prRefPlain(pr: PrRefTarget): string {
  return prRef(pr)
}

export function PrRef({ pr }: { pr: PrRefTarget; runId?: string | null; status?: ReviewRunStatus | null; full?: boolean; size?: 'xs' | 'sm' }) {
  return (
    <Text span size="xs" ff="monospace" c="dimmed">
      {prRef(pr)}
    </Text>
  )
}
