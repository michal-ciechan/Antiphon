import { useEffect, useRef } from 'react'
import { Anchor, Badge, Box } from '@mantine/core'
import { TbInbox } from 'react-icons/tb'
import { Link } from 'react-router'
import { useNeedsMeCount } from '../../api/teamHome'
import { newIds } from './needsMeVisuals'
import { SERVICE_WORKER_URL } from './PushToggle'

/**
 * GitHub #235: the Needs me count in the header, on every page and on phones (it replaces the desktop-only Decisions
 * badge). Links to the team home.
 */
export function NeedsMeBadge() {
  const count = useNeedsMeCount()
  const n = count.data?.count ?? 0
  useNeedsMeNotifier(count.data?.ids ?? null, count.data?.newest?.[0]?.title ?? null, count.data?.newest?.[0]?.link ?? '/')
  if (n === 0) return null
  return (
    <Anchor component={Link} to="/" underline="never" aria-label={`${n} things need you`}>
      <Badge size="sm" variant="filled" color="danger" leftSection={<TbInbox size={13} />} data-testid="needs-me-badge">
        {n}
        <Box component="span" visibleFrom="sm">
          {' '}need{n === 1 ? 's' : ''} me
        </Box>
      </Badge>
    </Anchor>
  )
}

/**
 * While a tab is open but hidden, a new Needs me item raises a notification from the page (through the service worker when
 * it is registered, so it looks the same as a server push and shares its tag). The server push covers closed tabs.
 */
export function useNeedsMeNotifier(ids: string[] | null, title: string | null, link: string) {
  const previous = useRef<string[] | null>(null)
  useEffect(() => {
    if (ids === null) return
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
  }, [ids, title, link])
}
