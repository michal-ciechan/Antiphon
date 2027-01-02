import { useEffect, useRef } from 'react'
import { newIds } from './needsMeVisuals'
import { SERVICE_WORKER_URL } from './PushToggle'

/** CARD-2940: a read this long after the one before (a sleeping laptop, a long outage) sets the baseline quietly. */
export const NOTICE_QUIET_AFTER_MS = 5 * 60_000

/**
 * While a tab is open but hidden, a new Needs me item raises a notification from the page (through the service worker when
 * it is registered, so it looks the same as a server push and shares its tag). The server push covers closed tabs.
 * CARD-2940: several hidden tabs of one browser show one notice: they share the tag, and a notice with a tag that is already
 * shown replaces it without a second alert. A browser subscribed to Web Push gets the entry from the server only, never from
 * the page too. `readAt` is the read's time (the query's dataUpdatedAt): the first read, and the first after a long pause,
 * set the baseline quietly.
 */
export function useNeedsMeNotifier(ids: string[] | null, title: string | null, link: string, viewer?: string, readAt?: number) {
  const previous = useRef<string[] | null>(null)
  const previousViewer = useRef(viewer)
  const lastRead = useRef<number | null>(null)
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
      lastRead.current = null
      return
    }
    const paused = readAt !== undefined && lastRead.current !== null && readAt - lastRead.current > NOTICE_QUIET_AFTER_MS
    if (readAt !== undefined) lastRead.current = readAt
    const added = paused ? [] : newIds(previous.current, ids)
    previous.current = ids
    if (added.length === 0 || typeof document === 'undefined' || !document.hidden) return
    if (typeof Notification === 'undefined' || Notification.permission !== 'granted') return
    const text = ids.length > 1 ? `${ids.length} things need you` : 'This needs you'
    const options = { body: title ?? '', tag: 'needs-me', data: { url: link }, icon: '/favicon.svg' }
    const show = async () => {
      const registration = 'serviceWorker' in navigator ? await navigator.serviceWorker.getRegistration(SERVICE_WORKER_URL) : undefined
      // The server's push (renotify) brings this entry to a subscribed browser; the page would alert a second time.
      if (registration && (await registration.pushManager?.getSubscription())) return
      if (registration) await registration.showNotification(text, options)
      else new Notification(text, options)
    }
    void show()
  }, [ids, title, link, viewer, readAt])
}
