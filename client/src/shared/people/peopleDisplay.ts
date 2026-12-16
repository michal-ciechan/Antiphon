/**
 * GitHub #329: how people are shown. A viewer chooses a display (My review settings; the instance's `People:Avatars:Display` until then)
 * and each place says how much room it has; together they pick the widest form the place may use, which steps down when it does not fit.
 */
export type PeopleDisplay = 'avatar' | 'letters' | 'full' | 'auto'

/** How much horizontal room a place gives a person: stacked chips and mobile, a table column, a header or a panel. */
export type PersonRoom = 'tight' | 'medium' | 'wide'

/** What a chip shows: the bare avatar, the avatar and the person's letters, or the avatar and their full name. */
export type PersonVariant = 'avatar' | 'letters' | 'full'

export const PEOPLE_DISPLAYS: readonly { value: PeopleDisplay; label: string }[] = [
  { value: 'auto', label: 'Auto' },
  { value: 'avatar', label: 'Avatars only' },
  { value: 'letters', label: 'Avatar + initials' },
  { value: 'full', label: 'Full names where room' },
]

/** The most letters a chip shows: the alias cut to this length. */
export const MAX_LETTERS = 6

export function isPeopleDisplay(value: unknown): value is PeopleDisplay {
  return value === 'avatar' || value === 'letters' || value === 'full' || value === 'auto'
}

/**
 * The widest form a place may use. The tightest places always show the bare avatar; Avatars only shows it everywhere; Avatar + initials
 * shows the letters elsewhere; Full names shows the full name elsewhere; Auto shows the full name in wide places and the letters in medium ones.
 */
export function personVariant(display: PeopleDisplay, room: PersonRoom): PersonVariant {
  if (room === 'tight' || display === 'avatar') return 'avatar'
  if (display === 'letters') return 'letters'
  if (display === 'full') return 'full'
  return room === 'wide' ? 'full' : 'letters'
}

/** The next narrower form, or null for the bare avatar. */
export function narrower(variant: PersonVariant): PersonVariant | null {
  return variant === 'full' ? 'letters' : variant === 'letters' ? 'avatar' : null
}

/** The next wider form up to `limit`, or null at it. */
export function wider(variant: PersonVariant, limit: PersonVariant): PersonVariant | null {
  if (variant === limit) return null
  const next = variant === 'avatar' ? 'letters' : 'full'
  return next === 'full' && limit === 'letters' ? null : next
}

/** A person's letters: their alias (the editable one, else their name's initials, else their login's first letters), at most six. */
export function personLetters(alias: string): string {
  return alias.slice(0, MAX_LETTERS)
}
