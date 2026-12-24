import { Text } from '@mantine/core'
import type { ReviewFindingDto } from '../../../../api/reviewEngine'
import { useSuggestion } from '../../../../shared/suggestions'
import { fmtAgo } from '../../reviewFormat'

const bare = (login: string) => login.replace(/\[bot\]$/i, '')

/** GitHub #383: a fix somebody asked for that has not arrived, so a request nobody acted on is not mistaken for a fix. */
export function FixProgressLine({ finding: f, now }: { finding: ReviewFindingDto; now: number }) {
  const on = useSuggestion('finding-progress')
  if (!on || !f.fixRequest) return null
  const { by, from, at } = f.fixRequest
  return (
    <Text size="xs" c="cyan.4" mt={2} data-testid={`finding-${f.key}-progress`}>
      {from ? `Fix requested from @${bare(from)}` : 'Fix requested'}
      <Text span size="xs" c="dimmed"> by {by}, {fmtAgo(at, now)}. Not in a push yet.</Text>
    </Text>
  )
}

/** The same in the list, short enough for the row's second line. */
export function FixProgressMark({ finding: f }: { finding: ReviewFindingDto }) {
  const on = useSuggestion('finding-progress')
  if (!on || !f.fixRequest) return null
  const text = f.fixRequest.from ? `asked @${bare(f.fixRequest.from)}` : 'fix requested'
  return <Text size="10px" fw={600} c="cyan.4" truncate maw={140} title={text} data-testid={`review-finding-${f.key}-progress`}>{text}</Text>
}
