import { useEffect, useRef } from 'react'
import { newIds } from './needsMeVisuals'
import { SERVICE_WORKER_URL } from './PushToggle'

/**
 * While a tab is open but hidden, a new Needs me item raises a notification from the page (through the service worker when
 * it is registered, so it looks the same as a server push and shares its tag). The server push covers closed tabs.
 */
export function useNeedsMeNotifier(ids: string[] | null, title: string | null, link: string, viewer?: string) {
  const previous = useRef<string[] | null>(null)
  const previousViewer = useRef(viewer)
  useEffect(() => {
    // CARD-2933: no count (the viewer changed, the count was dropped or is not read yet) resets the baseline, so the first
    // count that follows is compared with nothing and raises no notice. Review 2: so does another viewer whose count is
    // already stored, where the ids change directly without passing through null.
    if (viewer !== previousViewer.current) {
      previousViewer.current = viewer
      previous.current = null
    }
    if (ids === null) {
      previous.current = null
      return
    }
    const added = newIds(previous.current, ids)
    previous.current = ids
    if (added.length === 0 || typeof document === 'undefined' || !document.hidden) return
    if (typeof Notification === 'undefined' || Notification.permission !== 'granted') return
    const text = ids.length > 1 ? `${ids.length} things need you` : 'This needs you'
    const options = { body: title ?? '', tag: 'needs-me', data: { url: link }, icon: '/favicon.svg' }
    const show = async () => {
      const registration = 'serviceWorker' in navigator ? await navigator.serviceWorker.getRegistration(SERVICE_WORKER_URL) : undefined
      if (registration) await registration.showNotification(text, options)
      else new Notification(text, options)
    }
    void show()
  }, [ids, title, link, viewer])
}
