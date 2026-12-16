import type { AvatarConfigDto, AvatarIconDto, PersonDto } from '../../api/people'

/** GitHub #290: where the shipped icon pictures are served (client/public/avatars/icons, Fluent Emoji Flat, MIT). */
export function avatarIconUrl(key: string): string {
  return `${import.meta.env.BASE_URL}avatars/icons/${encodeURIComponent(key)}.svg`
}

/** Mantine colours that read as distinct and keep contrast with the alias in light and dark themes (Avatar autoContrast). */
export const AVATAR_COLORS = ['red', 'pink', 'grape', 'violet', 'indigo', 'blue', 'cyan', 'teal', 'green', 'lime', 'yellow', 'orange'] as const
export type AvatarColor = (typeof AVATAR_COLORS)[number]

/**
 * GitHub #289: initials of the display name or login, up to 3 (the server's PersonAvatars.DefaultAlias): the first letter of each word
 * (split on spaces, dots, dashes and underscores; a trailing `[bot]` and a leading `@` dropped), or the first two letters of one word.
 */
export function defaultAlias(displayName: string | null | undefined, login: string): string {
  let name = (displayName && displayName.trim()) || login
  name = name.trim().replace(/^@+/, '')
  if (name.toLowerCase().endsWith('[bot]')) name = name.slice(0, -5)
  const words = name
    .split(/[ ._-]+/)
    .map((w) => [...w].filter((c) => /[\p{L}\p{N}]/u.test(c)).join(''))
    .filter((w) => w.length > 0)
  const alias = words.length === 0 ? '?' : words.length === 1 ? [...words[0]].slice(0, 2).join('') : words.slice(0, 3).map((w) => [...w][0]).join('')
  return alias.toUpperCase()
}

/** A stable index from a login (FNV-1a over the lower-cased login). */
export function loginHash(login: string): number {
  let h = 0x811c9dc5
  for (const c of login.toLowerCase()) {
    h ^= c.codePointAt(0) ?? 0
    h = Math.imul(h, 0x01000193) >>> 0
  }
  return h
}

/**
 * How an avatar looks. `kind` is what the disc shows: an `icon` (`icon` the key, `imageUrl` its picture), the `alias`, or an `upload`
 * (`imageUrl` the picture). `badge` adds the alias as a small badge (the instance's `IconWithAlias` style).
 */
export interface AvatarLook {
  alias: string
  color: AvatarColor
  kind: 'icon' | 'alias' | 'upload'
  icon: string | null
  imageUrl: string | null
  displayName: string | null
  badge: boolean
}

/** GitHub #290: the icon a login shows until one is stored: the set's entry at the login's hash (the server's AvatarIconSet.FallbackFor). */
export function fallbackIcon(login: string, icons: readonly Pick<AvatarIconDto, 'key'>[]): string | null {
  return icons.length === 0 ? null : icons[loginHash(login) % icons.length].key
}

/**
 * GitHub #290: a person's look: their approved picture, their alias (when they chose it), their icon; for a login nobody stored, the
 * service icon for a bot, else the fallback icon (the alias while the icon set has not loaded).
 */
export function lookFor(
  login: string,
  person: Pick<PersonDto, 'shortAlias' | 'avatarIcon' | 'avatar'> | undefined,
  config: Pick<AvatarConfigDto, 'style' | 'icons' | 'serviceAccountIcon'> | undefined,
  color: AvatarColor,
  displayName: string | null,
): AvatarLook {
  const alias = person?.shortAlias || defaultAlias(displayName, login)
  const badge = config?.style === 'IconWithAlias'
  const base = { alias, color, displayName }
  const avatar = person?.avatar
  if (avatar?.kind === 'upload' && avatar.url) return { ...base, kind: 'upload', icon: avatar.icon, imageUrl: avatar.url, badge }
  if (avatar?.kind === 'alias') return { ...base, kind: 'alias', icon: null, imageUrl: null, badge: false }
  const icon =
    avatar?.icon ?? person?.avatarIcon ?? (isServiceLogin(login) ? (config?.serviceAccountIcon ?? 'robot') : fallbackIcon(login, config?.icons ?? []))
  return icon
    ? { ...base, kind: 'icon', icon, imageUrl: avatarIconUrl(icon), badge }
    : { ...base, kind: 'alias', icon: null, imageUrl: null, badge: false }
}

/** GitHub #290: icons whose key, name or a tag contains every word of the query (any case); all of them for a blank query. */
export function filterIcons<T extends AvatarIconDto>(icons: readonly T[], query: string): T[] {
  const words = query.toLowerCase().split(/\s+/).filter(Boolean)
  if (words.length === 0) return [...icons]
  return icons.filter((icon) => {
    const text = [icon.key, icon.name.toLowerCase(), ...icon.tags].join(' ')
    return words.every((w) => text.includes(w))
  })
}

/** A square crop of a picture: the source square's corner and side, in the picture's pixels. */
export interface SquareCrop {
  x: number
  y: number
  side: number
}

/**
 * GitHub #290: the square an upload keeps: the largest centred square at zoom 1, `zoom` times smaller beyond, moved by `panX`/`panY`
 * (0 left/top, 0.5 centre, 1 right/bottom) within the picture.
 */
export function cropSquare(width: number, height: number, zoom: number, panX = 0.5, panY = 0.5): SquareCrop {
  const side = Math.max(1, Math.floor(Math.min(width, height) / Math.max(1, zoom)))
  const clamp = (v: number) => Math.min(1, Math.max(0, v))
  return { x: Math.round((width - side) * clamp(panX)), y: Math.round((height - side) * clamp(panY)), side }
}

/** The CSS background that shows `crop` of a `width`x`height` picture in a `box`-pixel square (the upload's live preview). */
export function cropPreview(width: number, height: number, crop: SquareCrop, box: number) {
  const scale = box / crop.side
  return {
    backgroundSize: `${Math.round(width * scale)}px ${Math.round(height * scale)}px`,
    backgroundPosition: `${-Math.round(crop.x * scale)}px ${-Math.round(crop.y * scale)}px`,
  }
}

/** Output sizes to try for an upload, largest first, within the instance's pixel limit (the first PNG under the byte limit goes up). */
export function uploadSides(maxPixels: number): number[] {
  return [256, 192, 128, 96].filter((side) => side <= maxPixels)
}

/**
 * GitHub #289: colours for everyone known, so two people with the same alias never share a colour (while there are colours to go
 * round): each alias group takes its members in login order, each from its hashed colour onwards to the first one the group has not used.
 */
export function assignColors(people: readonly Pick<PersonDto, 'login' | 'displayName' | 'shortAlias'>[]): Map<string, AvatarColor> {
  const byAlias = new Map<string, string[]>()
  for (const p of people) {
    const alias = p.shortAlias || defaultAlias(p.displayName, p.login)
    byAlias.set(alias, [...(byAlias.get(alias) ?? []), p.login.toLowerCase()])
  }
  const colors = new Map<string, AvatarColor>()
  for (const logins of byAlias.values()) {
    const used = new Set<number>()
    for (const login of [...logins].sort()) {
      let i = loginHash(login) % AVATAR_COLORS.length
      for (let n = 0; n < AVATAR_COLORS.length && used.has(i); n++) i = (i + 1) % AVATAR_COLORS.length
      used.add(i)
      colors.set(login, AVATAR_COLORS[i])
    }
  }
  return colors
}

/**
 * A bot or service login (`*[bot]`, a `bot` word, an `svc-` account, a delegate, the release train; case and surrounding spaces
 * ignored): it gets the service icon (a robot) on first sight, and as a code owner it can't approve for a team (GitHub #287, re-exported
 * by reviewFormat). CARD-2517 D-4: the server's PersonAvatars.IsServiceLogin is the same rule; both test serviceLoginCases.json.
 */
export function isServiceLogin(login: string): boolean {
  const l = login.trim().toLowerCase()
  return (
    l.endsWith('[bot]') || /(^|[-_.])bot($|[-_.])/.test(l) || l.startsWith('svc-') || l.includes('delegate') || l === 'release-train'
  )
}

/** GitHub #289: a person's current status for the hover card: "reviewing 2", "3 PRs waiting". */
export function personStatus(reviewing: number, waiting: number): string[] {
  const parts: string[] = []
  if (reviewing > 0) parts.push(`reviewing ${reviewing}`)
  if (waiting > 0) parts.push(`${waiting} PR${waiting === 1 ? '' : 's'} waiting`)
  return parts
}

/** The colour of a login nobody listed: its hash. */
export function hashedColor(login: string): AvatarColor {
  return AVATAR_COLORS[loginHash(login) % AVATAR_COLORS.length]
}
