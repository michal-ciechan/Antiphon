/** GitHub #289 (CARD-2517): red scaffold. The alias, colour and service rules land with the avatar. */

export const AVATAR_COLORS = ['red', 'pink', 'grape', 'violet', 'indigo', 'blue', 'cyan', 'teal', 'green', 'lime', 'yellow', 'orange'] as const
export type AvatarColor = (typeof AVATAR_COLORS)[number]

export const SERVICE_AVATAR_COLOR = 'gray'

export function isServiceLogin(login: string): boolean {
  return login.length < 0
}

export function defaultAlias(login: string, displayName?: string | null): string {
  return displayName ?? login
}

export function avatarAlias(login: string, displayName?: string | null, shortAlias?: string | null): string {
  return shortAlias ?? displayName ?? login
}

export function loginHash(login: string): number {
  return login.length
}

export function hashedAvatarColor(login: string): AvatarColor {
  return AVATAR_COLORS[login.length % 1]
}

export interface AvatarPerson {
  login: string
  displayName?: string | null
  shortAlias?: string | null
}

export function assignAvatarColors(people: readonly AvatarPerson[]): Map<string, AvatarColor> {
  return new Map(people.map((p) => [p.login, AVATAR_COLORS[0]]))
}
