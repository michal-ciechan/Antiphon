/* GitHub #235: the Needs me service worker. The server sends a payload-less Web Push; this worker reads the count itself
   (same-origin, with the person's cookies) and shows one notification that replaces the previous one. No fetch handler:
   requests are never intercepted. */
self.addEventListener('install', () => self.skipWaiting())
self.addEventListener('activate', (event) => event.waitUntil(self.clients.claim()))

async function showNeedsMe() {
  let title = 'Antiphon: something needs you'
  let body = ''
  let url = '/'
  try {
    const response = await fetch('/api/needs-me/count', { credentials: 'include', cache: 'no-store' })
    if (response.ok) {
      const count = await response.json()
      const top = count.newest && count.newest[0]
      if (top) {
        title = count.count > 1 ? `${count.count} things need you` : 'This needs you'
        body = top.title
        url = top.link || '/'
      }
    }
  } catch (_) {
    // Offline or signed out: the generic text still says where to look.
  }
  await self.registration.showNotification(title, { body, tag: 'needs-me', renotify: true, data: { url }, icon: '/favicon.svg' })
}

self.addEventListener('push', (event) => event.waitUntil(showNeedsMe()))

self.addEventListener('notificationclick', (event) => {
  event.notification.close()
  const url = (event.notification.data && event.notification.data.url) || '/'
  event.waitUntil(
    (async () => {
      const windows = await self.clients.matchAll({ type: 'window', includeUncontrolled: true })
      for (const client of windows) {
        if ('focus' in client) {
          await client.focus()
          if ('navigate' in client) await client.navigate(url)
          return
        }
      }
      await self.clients.openWindow(url)
    })(),
  )
})
