import type { ReviewFindingReactionDto, ReviewFindingReactionsDto } from '../../../../api/reviewEngine'

/** GitHub #335: GitHub's reaction names as emoji. */
export const REACTION_EMOJI: Record<string, string> = {
  '+1': '\u{1F44D}',
  '-1': '\u{1F44E}',
  laugh: '\u{1F604}',
  hooray: '\u{1F389}',
  confused: '\u{1F615}',
  heart: '\u{2764}\u{FE0F}',
  rocket: '\u{1F680}',
  eyes: '\u{1F440}',
}

const MEANING_LABEL: Record<ReviewFindingReactionDto['meaning'], string> = {
  positive: 'Useful',
  negative: 'Noise or a false positive',
  ignored: 'Not counted',
}

/** Who reacted, by meaning: "Useful: dana 👍, lee ❤️ · Noise or a false positive: sam 👎". */
export function reactionsTooltip(reactions: ReviewFindingReactionsDto): string {
  return (['positive', 'negative', 'ignored'] as const)
    .map((meaning) => {
      const people = reactions.items.filter((i) => i.meaning === meaning)
      return people.length === 0 ? null
        : `${MEANING_LABEL[meaning]}: ${people.map((i) => `${i.login} ${REACTION_EMOJI[i.content] ?? i.content}`).join(', ')}`
    })
    .filter((part) => part !== null)
    .join(' \u00B7 ')
}
