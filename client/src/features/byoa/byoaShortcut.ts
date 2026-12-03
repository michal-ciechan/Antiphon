import { useEffect } from 'react'
import { useByoaUiStore } from './byoaContext'

/** GitHub #113: the keyboard shortcut that opens and closes the BYOA drawer. */
export const BYOA_SHORTCUT_LABEL = 'Alt+Shift+B'

/**
 * Alt+Shift+B (Option+Shift+B on a Mac), matched on the physical key so the Mac's Option characters do not matter.
 * Ignored while typing in a field, an editor or a terminal, where the keys belong to the text.
 */
export function isByoaShortcut(event: Pick<KeyboardEvent, 'altKey' | 'shiftKey' | 'ctrlKey' | 'metaKey' | 'code' | 'target'>): boolean {
  if (!event.altKey || !event.shiftKey || event.ctrlKey || event.metaKey || event.code !== 'KeyB') return false
  const target = event.target
  if (target instanceof HTMLElement) {
    if (target.isContentEditable) return false
    if (['INPUT', 'TEXTAREA', 'SELECT'].includes(target.tagName)) return false
    if (target.closest('.xterm')) return false
  }
  return true
}

/** Listens for the shortcut on the whole page while mounted (the header mounts it once). */
export function useByoaShortcut(): void {
  const toggle = useByoaUiStore((s) => s.toggle)
  useEffect(() => {
    const onKey = (event: KeyboardEvent) => {
      if (!isByoaShortcut(event)) return
      event.preventDefault()
      toggle()
    }
    window.addEventListener('keydown', onKey)
    return () => window.removeEventListener('keydown', onKey)
  }, [toggle])
}
