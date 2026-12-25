import { useCallback } from 'react'
import { useSearchParams } from 'react-router'

/**
 * GitHub #265: view state kept in the URL, so a copied link, a reload and back/forward show the same screen. The rule for every
 * route: the URL holds each piece of view state that differs from the route's default and nothing that equals it. A value that
 * cannot be read (an unknown enum value, a malformed flag) reads as the default, so old and hand-edited links keep working. Writes
 * replace the current history entry: a toggle does not add a back step.
 */

/** Sets or removes one search parameter (null or '' removes it), replacing the history entry. */
export function useSetUrlParam(): (name: string, value: string | null) => void {
  const [, setParams] = useSearchParams()
  return useCallback(
    (name: string, value: string | null) =>
      setParams(
        (previous) => {
          const next = new URLSearchParams(previous)
          if (value === null || value === '') next.delete(name)
          else next.set(name, value)
          return next
        },
        { replace: true },
      ),
    [setParams],
  )
}

/** Reads a flag: `1`/`true` is on, `0`/`false` off, anything else the default. */
export function readUrlFlag(params: URLSearchParams, name: string, defaultValue = false): boolean {
  const raw = params.get(name)
  if (raw === '1' || raw === 'true') return true
  if (raw === '0' || raw === 'false') return false
  return defaultValue
}

/** A flag in the URL: written as `1` (or `0` when the default is on) only while it differs from the default. */
export function useUrlFlag(name: string, defaultValue = false): [boolean, (value: boolean) => void] {
  const [params] = useSearchParams()
  const set = useSetUrlParam()
  const value = readUrlFlag(params, name, defaultValue)
  const update = useCallback((next: boolean) => set(name, next === defaultValue ? null : next ? '1' : '0'), [set, name, defaultValue])
  return [value, update]
}

/** Reads one of `values`; anything else is the default. */
export function readUrlEnum<T extends string>(params: URLSearchParams, name: string, values: readonly T[], defaultValue: T): T {
  const raw = params.get(name)
  return raw !== null && (values as readonly string[]).includes(raw) ? (raw as T) : defaultValue
}

/** One of a fixed set of values in the URL, absent while it is the default. */
export function useUrlEnum<T extends string>(name: string, values: readonly T[], defaultValue: T): [T, (value: T) => void] {
  const [params] = useSearchParams()
  const set = useSetUrlParam()
  const value = readUrlEnum(params, name, values, defaultValue)
  const update = useCallback((next: T) => set(name, next === defaultValue ? null : next), [set, name, defaultValue])
  return [value, update]
}

/** Free text in the URL (search boxes), absent while empty. */
export function useUrlText(name: string): [string, (value: string) => void] {
  const [params] = useSearchParams()
  const set = useSetUrlParam()
  const update = useCallback((next: string) => set(name, next === '' ? null : next), [set, name])
  return [params.get(name) ?? '', update]
}

/** Reads a comma-separated list, dropping blanks and, when `allowed` is given, unknown entries. */
export function readUrlList(params: URLSearchParams, name: string, allowed?: readonly string[]): string[] {
  return (params.get(name) ?? '')
    .split(',')
    .map((value) => value.trim())
    .filter((value) => value !== '' && (!allowed || allowed.includes(value)))
}
