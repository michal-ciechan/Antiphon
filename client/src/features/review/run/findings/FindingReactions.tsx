import { Group, Text, Tooltip } from '@mantine/core'
import type { ReviewFindingReactionDto, ReviewFindingReactionsDto } from '../../../../api/reviewEngine'
import { REACTION_EMOJI, reactionsTooltip } from './reactionMeta'

/**
 * GitHub #335: the reactions people left on the finding's GitHub comment, one count per reaction (counted ones first). A reaction is
 * feedback only: it never closes or dismisses the finding.
 */
export function FindingReactions({ reactions, testId }: { reactions?: ReviewFindingReactionsDto | null; testId?: string }) {
  if (!reactions || reactions.items.length === 0) return null
  const order = { positive: 0, negative: 1, ignored: 2 }
  const counts = new Map<string, { meaning: ReviewFindingReactionDto['meaning']; count: number }>()
  for (const item of reactions.items) {
    const entry = counts.get(item.content) ?? { meaning: item.meaning, count: 0 }
    entry.count++
    counts.set(item.content, entry)
  }
  const chips = [...counts.entries()].sort((a, b) => order[a[1].meaning] - order[b[1].meaning] || b[1].count - a[1].count)
  return (
    <Tooltip label={reactionsTooltip(reactions)} multiline maw={360}>
      <Group gap={6} wrap="nowrap" data-testid={testId} aria-label={`${reactions.positive} useful, ${reactions.negative} noise reactions`}>
        {chips.map(([content, { meaning, count }]) => (
          <Text key={content} size="xs" c={meaning === 'ignored' ? 'dimmed' : undefined}>
            {REACTION_EMOJI[content] ?? content} {count}
          </Text>
        ))}
      </Group>
    </Tooltip>
  )
}
