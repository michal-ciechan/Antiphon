import { describe, expect, it } from 'vitest'
import { slidesToOpen, type DeckStory } from './deckApi'

const story = (pending?: number[]): DeckStory =>
  ({ version: 1, pr: {} as DeckStory['pr'], slides: [], pending }) as unknown as DeckStory

// GitHub #218 (reopened): an outline-first deck writes the slide on screen when it is pending, and the next one only with prefetch.
describe('slidesToOpen', () => {
  it('opens the pending slide shown, 1-based', () => {
    expect(slidesToOpen(story([0, 2, 3]), 2, false)).toEqual([3])
  })
  it('does not prefetch the next slide by default', () => {
    expect(slidesToOpen(story([2, 3]), 2, false)).toEqual([3])
  })
  it('prefetches the next pending slide when prefetchNext is on', () => {
    expect(slidesToOpen(story([2, 3]), 2, true)).toEqual([3, 4])
  })
  it('opens nothing for a written slide or a deck with nothing pending', () => {
    expect(slidesToOpen(story([0]), 1, true)).toEqual([])
    expect(slidesToOpen(story(), 0, true)).toEqual([])
  })
})
