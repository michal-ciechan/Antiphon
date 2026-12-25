export { slideFromHash } from './deckApi'

/** The slide a key moves to from `current` (0-based) in a deck of `count`, or null when the key is not a deck key. */
export function slideForKey(key: string, current: number, count: number): number | null {
  if (key === 'ArrowRight' || key === 'PageDown' || key === ' ') return Math.min(count - 1, current + 1)
  if (key === 'ArrowLeft' || key === 'PageUp') return Math.max(0, current - 1)
  if (key === 'Home') return 0
  if (key === 'End') return count - 1
  if (/^[1-9]$/.test(key)) return Math.min(count - 1, Number(key) - 1)
  return null
}
