import { useCallback, useEffect } from 'react'
import { useSearchParams } from 'react-router'

/**
 * GitHub #116: whether the runs list shows finished runs (Merged, Closed, and Failed after
 * `Review:RunsList:FailedActiveDays`). The URL wins (`?finished=show` or `?finished=hide`, so a link opens the
 * same view), then this browser's last choice, then the default: hidden.
 */
export const SHOW_FINISHED_PARAM = 'finished'
export const SHOW_FINISHED_STORAGE_KEY = 'antiphon.review.runs.showFinished'

export function parseShowFinished(value: string | null): boolean | null {
  if (value === 'show' || value === 'true' || value === '1') return true
  if (value === 'hide' || value === 'false' || value === '0') return false
  return null
}

export function readStoredShowFinished(): boolean | null {
  try {
    return parseShowFinished(window.localStorage.getItem(SHOW_FINISHED_STORAGE_KEY))
  } catch {
    return null
  }
}

export function storeShowFinished(show: boolean): void {
  try {
    window.localStorage.setItem(SHOW_FINISHED_STORAGE_KEY, show ? 'show' : 'hide')
  } catch {
    // Private windows and blocked storage: the URL still carries the choice.
  }
}

/** The effective choice and a setter that writes both the URL (replace) and local storage. */
export function useShowFinished(): [boolean, (show: boolean) => void] {
  const [params, setParams] = useSearchParams()
  const fromUrl = parseShowFinished(params.get(SHOW_FINISHED_PARAM))
  const stored = fromUrl === null ? readStoredShowFinished() : null
  const show = fromUrl ?? stored ?? false

  const writeUrl = useCallback(
    (next: boolean) =>
      setParams(
        (current) => {
          const updated = new URLSearchParams(current)
          updated.set(SHOW_FINISHED_PARAM, next ? 'show' : 'hide')
          return updated
        },
        { replace: true },
      ),
    [setParams],
  )

  // A remembered "show" that the URL does not say yet goes into the URL, so a copied link opens the same view.
  useEffect(() => {
    if (fromUrl === null && stored === true) writeUrl(true)
  }, [fromUrl, stored, writeUrl])

  const setShow = useCallback(
    (next: boolean) => {
      storeShowFinished(next)
      writeUrl(next)
    },
    [writeUrl],
  )
  return [show, setShow]
}
