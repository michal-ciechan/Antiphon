/**
 * GitHub #289 (CARD-2517): what a person's avatar shows, without React. The alias is the person's own short alias, else up to
 * three initials from the display name or login. The colour comes from a stable hash of the login; when two people in the
 * directory share an alias, the later one (by login) steps to the next free colour, so same initials never share a colour while
 * there are colours left.
 */

/** Mantine palette colours with a filled shade; text contrast comes from Mantine's `autoContrast`. */
export const AVATAR_COLORS = ['red', 'pink', 'grape', 'violet', 'indigo', 'blue', 'cyan', 'teal', 'green', 'lime', 'yellow', 'orange'] as const
export type AvatarColor = (typeof AVATAR_COLORS)[number]

export const SERVICE_AVATAR_COLOR = 'gray'

/**
 * A bot or automation login (the server's `PersonProfiles.IsServiceAccount`): `name[bot]`, a "bot" word (`ci-bot`, the
 * review queue's GitHub #287 rule), `svc-*`, delegates, the release train.
 */
export function isServiceLogin(login: string): boolean {
  const value = login.trim().toLowerCase()
  return (
    value.endsWith('[bot]') ||
    /(^|[-_.])bot($|[-_.])/.test(value) ||
    value.startsWith('svc-') ||
    value.includes('delegate') ||
    value === 'release-train'
  )
}

/** Up to three initials: one per word of the display name (or login), or the first two characters of a single word. */
export function defaultAlias(login: string, displayName?: string | null): string {
  const source = displayName?.trim() || login.trim().replace(/\[bot\]$/i, '').replace(/^svc-/i, '')
  const words = source
    .split(/[\s._-]+/)
    .map((w) => Array.from(w).filter((ch) => /[\p{L}\p{N}]/u.test(ch)).join(''))
    .filter((w) => w.length > 0)
  if (words.length === 0) return '?'
  const letters = words.length === 1 ? Array.from(words[0]).slice(0, 2) : words.slice(0, 3).map((w) => Array.from(w)[0])
  return letters.join('').toUpperCase()
}

/** The alias the avatar shows: the person's own, else initials. */
export function avatarAlias(login: string, displayName?: string | null, shortAlias?: string | null): string {
  return shortAlias?.trim() || defaultAlias(login, displayName)
}

/** FNV-1a over the lower-cased login: stable across sessions and machines. */
export function loginHash(login: string): number {
  let hash = 0x811c9dc5
  for (const ch of login.trim().toLowerCase()) {
    hash ^= ch.codePointAt(0) ?? 0
    hash = Math.imul(hash, 0x01000193) >>> 0
  }
  return hash >>> 0
}

/** The colour from the login alone (a person not in the directory). */
export function hashedAvatarColor(login: string): AvatarColor {
  return AVATAR_COLORS[loginHash(login) % AVATAR_COLORS.length]
}

export interface AvatarPerson {
  login: string
  displayName?: string | null
  shortAlias?: string | null
}

/**
 * Colours for a directory of people, keyed by lower-cased login. Each person starts at their hashed colour; within a group that
 * shares an alias, people are taken in login order and each steps to the next colour no one earlier in the group took.
 */
export function assignAvatarColors(people: readonly AvatarPerson[]): Map<string, AvatarColor> {
  const groups = new Map<string, AvatarPerson[]>()
  for (const person of people) {
    const alias = avatarAlias(person.login, person.displayName, person.shortAlias)
    const group = groups.get(alias) ?? []
    group.push(person)
    groups.set(alias, group)
  }
  const colors = new Map<string, AvatarColor>()
  for (const group of groups.values()) {
    const taken = new Set<number>()
    const ordered = [...group].sort((a, b) => a.login.toLowerCase().localeCompare(b.login.toLowerCase()))
    for (const person of ordered) {
      let index = loginHash(person.login) % AVATAR_COLORS.length
      for (let step = 0; step < AVATAR_COLORS.length && taken.has(index); step++) index = (index + 1) % AVATAR_COLORS.length
      taken.add(index)
      colors.set(person.login.toLowerCase(), AVATAR_COLORS[index])
    }
  }
  return colors
}
