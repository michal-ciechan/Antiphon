import { useMemo } from 'react'
import { usePeople } from '../../api/people'
import { AVATAR_ICONS, assignColors, defaultAlias, hashedColor, isServiceLogin, type AvatarLook } from './avatars'

/** GitHub #289: everyone known, by lower-cased login, with the colours that keep equal aliases apart. */
export function usePeopleIndex() {
  const people = usePeople()
  return useMemo(() => {
    const list = people.data ?? []
    return { byLogin: new Map(list.map((p) => [p.login.toLowerCase(), p])), colors: assignColors(list) }
  }, [people.data])
}

/** GitHub #289: how a person's avatar looks: the chosen icon (a robot for a service login), else the alias on the person's colour. */
export function usePersonLook(login: string, displayName?: string | null): AvatarLook {
  const { byLogin, colors } = usePeopleIndex()
  const key = login.toLowerCase()
  const person = byLogin.get(key)
  const name = displayName || person?.displayName || null
  const iconKey = person?.avatarIcon ?? (isServiceLogin(login) ? 'robot' : null)
  return {
    alias: person?.shortAlias || defaultAlias(name, login),
    color: colors.get(key) ?? hashedColor(login),
    icon: iconKey ? (AVATAR_ICONS[iconKey] ?? null) : null,
    displayName: name,
  }
}
