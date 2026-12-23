import { useMediaQuery } from '@mantine/hooks'

/** True on a narrow screen. */
export function usePhone(): boolean {
  return useMediaQuery('(max-width: 48em)') ?? false
}
