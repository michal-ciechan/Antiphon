import { useEffect, useState } from 'react'
import { Button, Tooltip } from '@mantine/core'
import { notifications } from '@mantine/notifications'
import { TbBell, TbBellOff } from 'react-icons/tb'
import { getApiErrorMessage } from '../../api/client'
import { subscribePush, unsubscribePush, usePushConfig } from '../../api/teamHome'
import { vapidKeyBytes } from './needsMeVisuals'

type PushState = 'unsupported' | 'off' | 'on' | 'blocked'

export const SERVICE_WORKER_URL = '/sw.js'

function supported(): boolean {
  return typeof window !== 'undefined' && window.isSecureContext && 'serviceWorker' in navigator && 'PushManager' in window
    && typeof Notification !== 'undefined'
}

/**
 * GitHub #235: turn Needs me push on or off for this browser. On subscribes through the service worker with the server's
 * VAPID key; the server then pushes when something new needs you, even with the tab closed.
 */
export function PushToggle() {
  const config = usePushConfig()
  const [state, setState] = useState<PushState>(() => (supported() ? 'off' : 'unsupported'))
  const [busy, setBusy] = useState(false)

  useEffect(() => {
    if (!supported()) return
    if (Notification.permission === 'denied') {
      setState('blocked')
      return
    }
    void navigator.serviceWorker.getRegistration(SERVICE_WORKER_URL).then(async (registration) => {
      const subscription = await registration?.pushManager.getSubscription()
      setState(subscription ? 'on' : 'off')
    })
  }, [])

  if (state === 'unsupported' || !config.data?.enabled || !config.data.publicKey) return null

  const turnOn = async () => {
    setBusy(true)
    try {
      const permission = await Notification.requestPermission()
      if (permission !== 'granted') {
        setState(permission === 'denied' ? 'blocked' : 'off')
        return
      }
      const registration = await navigator.serviceWorker.register(SERVICE_WORKER_URL)
      await navigator.serviceWorker.ready
      const subscription = await registration.pushManager.subscribe({
        userVisibleOnly: true,
        applicationServerKey: vapidKeyBytes(config.data!.publicKey!),
      })
      await subscribePush(subscription.toJSON())
      setState('on')
      notifications.show({ color: 'green', message: 'Notifications on: you will be told when something needs you.' })
    } catch (error) {
      notifications.show({ color: 'red', message: getApiErrorMessage(error, 'Could not turn notifications on') })
    } finally {
      setBusy(false)
    }
  }

  const turnOff = async () => {
    setBusy(true)
    try {
      const registration = await navigator.serviceWorker.getRegistration(SERVICE_WORKER_URL)
      const subscription = await registration?.pushManager.getSubscription()
      if (subscription) {
        await unsubscribePush(subscription.endpoint)
        await subscription.unsubscribe()
      }
      setState('off')
    } finally {
      setBusy(false)
    }
  }

  if (state === 'blocked')
    return (
      <Tooltip label="Notifications are blocked for this site in the browser settings." withArrow>
        <Button size="compact-xs" variant="subtle" color="gray" leftSection={<TbBellOff size={12} />} disabled>
          Notifications blocked
        </Button>
      </Tooltip>
    )

  return state === 'on' ? (
    <Button size="compact-xs" variant="subtle" color="gray" leftSection={<TbBell size={12} />} loading={busy} onClick={() => void turnOff()}>
      Notifications on
    </Button>
  ) : (
    <Tooltip label="Get a browser notification when something new needs you, even with this tab closed." withArrow multiline w={260}>
      <Button size="compact-xs" variant="light" leftSection={<TbBell size={12} />} loading={busy} onClick={() => void turnOn()}>
        Notify me
      </Button>
    </Tooltip>
  )
}
