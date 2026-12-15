import { Anchor, Text } from '@mantine/core'
import type { ReviewEvalCasePullDto } from '../../../api/reviewEvals'
import { PrRef } from '../../../shared/PrRef'

/**
 * GitHub #286: what an eval case reviews: its pull request (a link to it, with the case's run beside it), or for a commit pair with no
 * pull request the range, linked to the code host's compare view when the host is known.
 */
export function EvalCasePull({ pull, runId }: { pull: ReviewEvalCasePullDto | null | undefined; runId?: string | null }) {
  if (!pull) return null
  if (pull.prNumber != null) return <PrRef repo={pull.repo} number={pull.prNumber} url={pull.url} runId={runId} full />
  if (!pull.baseSha || !pull.headSha) return null
  const range = `${pull.repo} ${pull.baseSha.slice(0, 7)}...${pull.headSha.slice(0, 7)}`
  return pull.url ? (
    <Anchor href={pull.url} target="_blank" rel="noopener noreferrer" size="xs" ff="monospace" c="dimmed" onClick={(e) => e.stopPropagation()}
      data-testid="eval-case-compare">
      {range}
    </Anchor>
  ) : (
    <Text span size="xs" ff="monospace" c="dimmed" data-testid="eval-case-compare">
      {range}
    </Text>
  )
}
