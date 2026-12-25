import { useMemo } from 'react'
import { useAvatarConfig, usePeople } from '../../api/people'
import { assignColors, hashedColor, lookFor, type AvatarLook } from './avatars'

/** GitHub #289: everyone known, by lower-cased login, with the colours that keep equal aliases apart. */
export function usePeopleIndex() {
  const people = usePeople()
  return useMemo(() => {
    const list = people.data ?? []
    return { byLogin: new Map(list.map((p) => [p.login.toLowerCase(), p])), colors: assignColors(list) }
  }, [people.data])
}

/**
 * GitHub #289: how a person's avatar looks. GitHub #290: their picture, chosen alias or icon (as the people list reports it), else the
 * service icon or the fallback icon from the icon set; the alias while nothing has loaded.
 */
export function usePersonLook(login: string, displayName?: string | null): AvatarLook {
  const { byLogin, colors } = usePeopleIndex()
  const config = useAvatarConfig()
  const key = login.toLowerCase()
  const person = byLogin.get(key)
  return lookFor(login, person, config.data, colors.get(key) ?? hashedColor(login), displayName || person?.displayName || null)
}
