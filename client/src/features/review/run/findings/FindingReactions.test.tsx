import { describe, expect, test } from 'vitest'
import type { ReviewFindingReactionsDto } from '../../../../api/reviewEngine'
import { renderWithProviders, screen } from '../../../../test/utils'
import { FindingReactions } from './FindingReactions'
import { reactionsTooltip } from './reactionMeta'

const reactions: ReviewFindingReactionsDto = {
  positive: 2,
  negative: 1,
  items: [
    { login: 'dana', content: '+1', meaning: 'positive', reactedAt: '2026-12-17T10:00:00Z' },
    { login: 'sam', content: '-1', meaning: 'negative', reactedAt: '2026-12-17T10:01:00Z' },
    { login: 'lee', content: '+1', meaning: 'positive', reactedAt: '2026-12-17T10:02:00Z' },
    { login: 'kim', content: 'eyes', meaning: 'ignored', reactedAt: '2026-12-17T10:03:00Z' },
  ],
}

describe('GH335 finding reactions', () => {
  test('one count per reaction, the counted ones first, and who reacted in the tooltip', () => {
    renderWithProviders(<FindingReactions reactions={reactions} testId="reactions" />)
    const chips = screen.getByTestId('reactions')
    expect(chips).toHaveTextContent('\u{1F44D} 2\u{1F44E} 1\u{1F440} 1')
    expect(chips).toHaveAttribute('aria-label', '2 useful, 1 noise reactions')
    expect(reactionsTooltip(reactions)).toBe(
      'Useful: dana \u{1F44D}, lee \u{1F44D} · Noise or a false positive: sam \u{1F44E} · Not counted: kim \u{1F440}')
  })

  test('nothing is shown before a reaction was seen', () => {
    renderWithProviders(<FindingReactions reactions={null} testId="reactions" />)
    expect(screen.queryByTestId('reactions')).toBeNull()
    renderWithProviders(<FindingReactions reactions={{ positive: 0, negative: 0, items: [] }} testId="reactions" />)
    expect(screen.queryByTestId('reactions')).toBeNull()
  })
})
