import { expect, it } from 'vitest'
import { currentEntry } from './menuItems'

it.each([
  ['/', '/'],
  ['/attention', '/'],
  ['/boards/b1', '/boards'],
  ['/thread/card-12', '/boards'],
  ['/plans', '/plans'],
  ['/reviews', '/reviews'],
  ['/reviews/run-1', '/reviews'],
  ['/reviews/costs', '/reviews/costs'],
  ['/reviews/stats/people', '/reviews/stats/code-host'],
  ['/review-queue', '/'],
  ['/inbox', '/'],
  ['/guides', null],
])('%s belongs to %s', (path, entry) => {
  expect(currentEntry(path)).toBe(entry)
})
