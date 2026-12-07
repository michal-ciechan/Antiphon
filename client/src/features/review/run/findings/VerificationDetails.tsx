import { Stack, Text, Tooltip } from '@mantine/core'
import type { ReviewFindingDto, ReviewVerification } from '../../../../api/reviewEngine'

const placementLabel = { inline: 'inline', summary: 'in the summary', belowBar: 'below the bar', notPosted: 'not posted' } as const
const placementShort = { inline: 'inline', summary: 'summary', belowBar: 'below-bar', notPosted: 'not posted' } as const

/**
 * GitHub #155: the reviewer's confidence and the verifier's facts score side by side, with the one the posting bar compared
 * marked, and where the finding was placed. Findings placed before it was recorded show the reviewer's confidence only.
 * GitHub #167: the tooltip adds why it was placed there.
 */
export function PlacementScores({
  finding: f,
}: {
  finding: Pick<ReviewFindingDto, 'confidence' | 'verifierFacts' | 'verification' | 'placedBy' | 'placement'> & Partial<Pick<ReviewFindingDto, 'placementReason'>>
}) {
  const facts = f.verifierFacts ?? f.verification?.facts ?? null
  const mark = (by: 'reviewer' | 'facts') => (f.placedBy === by ? '*' : '')
  const label =
    (f.placedBy
      ? `The posting bar compared the ${f.placedBy === 'facts' ? "verifier's facts score" : "reviewer's confidence"} (marked *)` +
        (f.placement ? `; placed ${placementLabel[f.placement] ?? f.placement}` : '')
      : "Reviewer confidence; the posting bar compares it with the round's minimum") + (f.placementReason ? `. ${f.placementReason}` : '')
  return (
    <Tooltip label={label}>
      <Text size="xs" ff="monospace" c="gray.4" data-testid="review-finding-scores">
        p {f.confidence.toFixed(2)}
        {mark('reviewer')}
        {facts != null && ` · facts ${facts.toFixed(2)}${mark('facts')}`}
        {f.placedBy && f.placement && ` · ${placementShort[f.placement] ?? f.placement}`}
      </Text>
    </Tooltip>
  )
}

export function VerificationDetails({ verification }: { verification?: ReviewVerification | null }) {
  if (!verification) return null
  const { facts, worth, factsReason, worthReason } = verification
  return (
    <Stack gap={0}>
      <Text size="xs" c="dimmed">
        Facts hold {facts?.toFixed(2) ?? 'unscored'}{factsReason ? ` · ${factsReason}` : ''}
      </Text>
      <Text size="xs" c="dimmed">
        Worth raising {worth?.toFixed(2) ?? 'unscored'}{worthReason ? ` · ${worthReason}` : ''}
      </Text>
    </Stack>
  )
}
