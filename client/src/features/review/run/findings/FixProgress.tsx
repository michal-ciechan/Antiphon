import { Text } from '@mantine/core'
import type { ReviewFindingDto } from '../../../../api/reviewEngine'
import { useSuggestion } from '../../../../shared/suggestions'
import { fmtAgo } from '../../reviewFormat'

const bare = (login: string) => login.replace(/\[bot\]$/i, '')

/**
 * GitHub #383, #384: how far the fix is: what is left of a partly fixed finding, or a fix somebody asked for that has not arrived, so
 * neither is mistaken for a fix.
 */
export function FixProgressLine({ finding: f, now }: { finding: ReviewFindingDto; now: number }) {
  const on = useSuggestion('finding-progress')
  if (!on) return null
  const asked = f.fixRequest
  return (
    <>
      {f.partlyFixed && (
        <Text size="xs" c="warning.4" mt={2} style={{ overflowWrap: 'anywhere' }} data-testid={`finding-${f.key}-partly`}>
          {f.remaining ? 'Partly fixed. Left open: ' : 'Partly fixed'}
          {f.remaining && <Text span size="xs" c="gray.4">{f.remaining}</Text>}
        </Text>
      )}
      {asked && (
        <Text size="xs" c="cyan.4" mt={2} data-testid={`finding-${f.key}-progress`}>
          {asked.from ? `Fix requested from @${bare(asked.from)}` : 'Fix requested'}
          <Text span size="xs" c="dimmed"> by {asked.by}, {fmtAgo(asked.at, now)}. Not in a push yet.</Text>
        </Text>
      )}
    </>
  )
}

/** The same in the list, short enough for the row's second line. */
export function FixProgressMark({ finding: f }: { finding: ReviewFindingDto }) {
  const on = useSuggestion('finding-progress')
  if (!on || !(f.fixRequest || f.partlyFixed)) return null
  const [text, color] = f.partlyFixed ? ['partly fixed', 'warning.4']
    : [f.fixRequest?.from ? `asked @${bare(f.fixRequest.from)}` : 'fix requested', 'cyan.4']
  return (
    <Text size="10px" fw={600} c={color} truncate maw={140} title={f.remaining ?? text} data-testid={`review-finding-${f.key}-progress`}>
      {text}
    </Text>
  )
}
