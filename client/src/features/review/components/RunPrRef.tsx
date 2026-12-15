import type { MantineSize } from '@mantine/core'
import type { ReviewRunSummaryDto } from '../../../api/reviewEngine'
import { PrRef } from '../../../shared/PrRef'
import { prStateOf } from '../../../shared/prLinks'

/** GitHub #286: a run's pull request reference: a link to the PR with a hover card (title, author, state, branches). */
export function RunPrRef({
  run,
  runLink = false,
  full = false,
  size,
  dimmed,
}: {
  run: Pick<ReviewRunSummaryDto, 'id' | 'subject' | 'status'>
  /** also an icon to the Antiphon run (where the row itself does not open it) */
  runLink?: boolean
  full?: boolean
  size?: MantineSize
  dimmed?: boolean
}) {
  const s = run.subject
  return (
    <PrRef repo={s.repo} number={s.prNumber} url={s.url} runId={runLink ? run.id : null} full={full} size={size} dimmed={dimmed}
      details={{ title: s.title, author: s.authorLogin, state: prStateOf(run.status, s.isDraft), baseRef: s.baseRef, headRef: s.headRef }} />
  )
}
