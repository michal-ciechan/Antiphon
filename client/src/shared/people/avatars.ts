import type { IconType } from 'react-icons'
import {
  TbAlien, TbAnchor, TbApple, TbBell, TbBike, TbBolt, TbBook, TbBug, TbButterfly, TbCactus, TbCamera, TbCar, TbCarrot, TbCat, TbCloud, TbCoffee,
  TbCompass, TbCrown, TbDiamond, TbDog, TbFeather, TbFish, TbFlame, TbFlask, TbGhost, TbGift, TbHeart, TbKey, TbLeaf, TbMoon, TbMountain,
  TbMushroom, TbMusic, TbPalette, TbPaw, TbPizza, TbPlane, TbPlant, TbPuzzle, TbRobot, TbRocket, TbSailboat, TbShield, TbSnowflake, TbStar,
  TbSun, TbTool, TbTree, TbUmbrella, TbWorld,
} from 'react-icons/tb'
import type { PersonDto } from '../../api/people'

/** GitHub #289: the icons a person may choose, by the key the server stores (PersonAvatars.Icons). GitHub #290 replaces the set. */
export const AVATAR_ICONS: Record<string, IconType> = {
  robot: TbRobot, tool: TbTool, rocket: TbRocket, bolt: TbBolt, bug: TbBug, cat: TbCat, dog: TbDog, coffee: TbCoffee, star: TbStar,
  tree: TbTree, leaf: TbLeaf, flame: TbFlame, anchor: TbAnchor, bell: TbBell, book: TbBook, camera: TbCamera, cloud: TbCloud,
  compass: TbCompass, crown: TbCrown, diamond: TbDiamond, feather: TbFeather, fish: TbFish, flask: TbFlask, gift: TbGift, world: TbWorld,
  heart: TbHeart, key: TbKey, moon: TbMoon, music: TbMusic, palette: TbPalette, plane: TbPlane, puzzle: TbPuzzle, shield: TbShield,
  sun: TbSun, umbrella: TbUmbrella, plant: TbPlant, cactus: TbCactus, mushroom: TbMushroom, pizza: TbPizza, apple: TbApple,
  carrot: TbCarrot, bike: TbBike, car: TbCar, sailboat: TbSailboat, ghost: TbGhost, alien: TbAlien, butterfly: TbButterfly, paw: TbPaw,
  snowflake: TbSnowflake, mountain: TbMountain,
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

export interface AvatarLook {
  alias: string
  color: AvatarColor
  icon: IconType | null
  displayName: string | null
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
 * ignored): its avatar is a robot unless an icon was chosen, and as a code owner it can't approve for a team (GitHub #287, re-exported by
 * reviewFormat). CARD-2517 D-4: the server's PersonAvatars.IsServiceAccount is the same rule; both test serviceLoginCases.json.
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
