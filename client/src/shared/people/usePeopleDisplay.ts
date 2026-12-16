import { useQuery } from '@tanstack/react-query'
import { useLayoutEffect, useRef, useState, type RefObject } from 'react'
import { apiGet } from '../../api/client'
import { useAvatarConfig } from '../../api/people'
import { isPeopleDisplay, narrower, wider, type PeopleDisplay, type PersonVariant } from './peopleDisplay'

/** GitHub #329: the review preferences' query key, shared with the deck and summary layout readers. */
export const reviewPreferencesKey = ['reviewPreferences'] as const

/**
 * GitHub #329: the viewer's people display: their own (My review settings), else the instance's `People:Avatars:Display`, else Auto.
 * `enabled` false reads nothing and answers the instance's (or Auto).
 */
export function usePeopleDisplay(enabled = true): PeopleDisplay {
  const prefs = useQuery({
    queryKey: reviewPreferencesKey,
    queryFn: () => apiGet<{ peopleDisplay?: string | null }>('/review-preferences'),
    enabled,
    retry: false,
    staleTime: 60_000,
  })
  const config = useAvatarConfig()
  const own = prefs.data?.peopleDisplay
  if (enabled && isPeopleDisplay(own)) return own
  const instance = config.data?.display
  return isPeopleDisplay(instance) ? instance : 'auto'
}

/**
 * GitHub #329: the form a chip shows when it may step down: `wanted` while its label fits, a narrower form while the label is cut (the
 * full name truncated, the letters past the space), and wider again, up to `wanted`, once the space is back. `label` is the element whose
 * cut is measured; the space is its chip's parent. Without ResizeObserver (tests, old browsers) the chip shows `wanted`.
 */
export function useFittedVariant(chip: RefObject<HTMLElement | null>, label: RefObject<HTMLElement | null>, wanted: PersonVariant,
  enabled: boolean): PersonVariant {
  const [shown, setShown] = useState<{ wanted: PersonVariant; variant: PersonVariant }>({ wanted, variant: wanted })
  const natural = useRef<Partial<Record<PersonVariant, number>>>({})
  const variant = shown.wanted === wanted ? shown.variant : wanted
  useLayoutEffect(() => {
    const element = chip.current
    const parent = element?.parentElement
    if (!enabled || !element || !parent || typeof ResizeObserver === 'undefined') return
    const check = () => {
      const text = label.current
      const width = element.scrollWidth
      if (text) natural.current[variant] = Math.max(natural.current[variant] ?? 0, width + Math.max(0, text.scrollWidth - text.clientWidth))
      const cut = (text != null && text.scrollWidth > text.clientWidth + 1) || element.getBoundingClientRect().width > parent.clientWidth + 1
      const next = cut ? narrower(variant) : wider(variant, wanted)
      if (cut && next) setShown({ wanted, variant: next })
      else if (!cut && next && (natural.current[next] ?? Number.POSITIVE_INFINITY) <= parent.clientWidth) setShown({ wanted, variant: next })
    }
    const observer = new ResizeObserver(check)
    observer.observe(parent)
    check()
    return () => observer.disconnect()
  }, [chip, label, enabled, wanted, variant])
  return enabled ? variant : wanted
}
