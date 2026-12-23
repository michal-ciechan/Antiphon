import { describe, expect, it } from 'vitest'
import { entriesThatFit, isCurrent } from './topNavModel'

describe('entriesThatFit', () => {
  it('shows every entry when they all fit, without keeping room for "More"', () => {
    expect(entriesThatFit([50, 50, 50], 182)).toBe(3)
  })

  it('keeps room for "More" as soon as one entry does not fit', () => {
    expect(entriesThatFit([50, 50, 50], 181)).toBe(1)
  })

  it('shows every entry before the width is known', () => {
    expect(entriesThatFit([50, 50], 0)).toBe(2)
  })
})

describe('isCurrent', () => {
  it('marks a page under an entry, but not a page whose address only starts the same', () => {
    const reviews = { to: '/reviews', label: 'Reviews' }
    expect(isCurrent(reviews, '/reviews/costs')).toBe(true)
    expect(isCurrent(reviews, '/reviews-old')).toBe(false)
  })

  it('marks Home on the home page only', () => {
    expect(isCurrent({ to: '/', label: 'Home', end: true }, '/agents')).toBe(false)
  })
})
