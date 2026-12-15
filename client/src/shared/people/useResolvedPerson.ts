import { usePeople, type PersonDto } from '../../api/people'
import { assignAvatarColors, avatarAlias, hashedAvatarColor, isServiceLogin, SERVICE_AVATAR_COLOR, type AvatarColor } from './avatarIdentity'

/** GitHub #289 (CARD-2517): a login resolved to what its avatar shows, from the people directory when it is readable. */

const colorsByDirectory = new WeakMap<readonly PersonDto[], Map<string, AvatarColor>>()

function directoryColors(people: readonly PersonDto[]): Map<string, AvatarColor> {
  let colors = colorsByDirectory.get(people)
  if (!colors) {
    colors = assignAvatarColors(people)
    colorsByDirectory.set(people, colors)
  }
  return colors
}

export interface ResolvedPerson {
  login: string
  name: string
  alias: string
  color: AvatarColor | typeof SERVICE_AVATAR_COLOR
  isService: boolean
  hasOwnAlias: boolean
}

/** The person behind a login, from the people directory when it is readable, else from the login alone. */
export function useResolvedPerson(login: string, displayName?: string | null): ResolvedPerson {
  const people = usePeople()
  const key = login.toLowerCase()
  const person = people.data?.find((p) => p.login.toLowerCase() === key)
  const name = person?.displayName ?? displayName ?? login
  const isService = person?.isService ?? isServiceLogin(login)
  const ownAlias = person?.shortAlias ?? null
  const alias = avatarAlias(login, person?.displayName ?? displayName, ownAlias)
  const color = isService ? SERVICE_AVATAR_COLOR : (people.data ? directoryColors(people.data).get(key) : undefined) ?? hashedAvatarColor(login)
  return { login, name, alias, color, isService, hasOwnAlias: !!ownAlias }
}

/** The full name as screen readers and the tooltip read it: never the alias alone. */
export function avatarLabel(person: Pick<ResolvedPerson, 'name' | 'login'>): string {
  return person.name === person.login ? `@${person.login}` : `${person.name} (@${person.login})`
}

