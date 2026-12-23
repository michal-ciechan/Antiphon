import { useMediaQuery } from '@mantine/hooks'
import { useSuggestion } from './suggestions'

/** True on a narrow screen while the named suggestion is on. */
export function usePhoneSuggestion(id: string): boolean {
  const narrow = useMediaQuery('(max-width: 48em)') ?? false
  return useSuggestion(id) && narrow
}
