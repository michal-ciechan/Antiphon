import { useEffect, useRef, type RefObject } from 'react'
import type { HubConnection } from '@microsoft/signalr'
import { notifications } from '@mantine/notifications'
import { apiGet } from '../api/client'
import { useConnectionStore } from '../stores/connectionStore'

const OPERATOR_ALERTS_PAGE_SIZE = 100

export interface AlertRaisedPayload {
  id: string
  severity: 'Info' | 'Warning' | 'Error' | 'Critical'
  source: string
  title: string
  detail: string | null
  agentId: string | null
  createdAt: string
}

/**
 * App-level handler for the broadcast `AlertRaised` event (supervision/reconciler/launch alerts).
 * Error+ shows an in-app toast (Warning/Info stay in the incidents drawer and the alert sinks);
 * Critical also raises a desktop notification when the tab is hidden.
 *
 * Mount once alongside the other global SignalR hooks.
 */
export function useAlertToasts(connectionRef: RefObject<HubConnection | null>) {
  const seen = useRef(new Set<string>())
  useEffect(() => {
    const connection = connectionRef.current
    if (!connection) return

    const handler = (payload: AlertRaisedPayload) => {
      if (payload.severity !== 'Error' && payload.severity !== 'Critical') return
      if (seen.current.has(payload.id)) return
      seen.current.add(payload.id)
      // Reconnects and page reloads can replay a pending incident. Keep only IDs in tab storage.
      try {
        const key = 'antiphon.operator-alert.' + payload.id
        if (sessionStorage.getItem(key)) return
        sessionStorage.setItem(key, '1')
      } catch { /* Storage can be disabled. The mounted handler still deduplicates. */ }

      notifications.show({
        id: payload.id,
        title: `${payload.severity}: ${payload.title}`,
        message: payload.detail ?? payload.source,
        color: payload.severity === 'Critical' ? 'red' : 'orange',
        autoClose: payload.severity === 'Critical' ? false : 8000,
      })

      if (payload.severity !== 'Critical') return
      if (typeof Notification === 'undefined' || !document.hidden) return
      if (Notification.permission === 'granted') {
        new Notification(`Critical: ${payload.title}`, { body: payload.detail ?? payload.source, tag: payload.id })
      } else if (Notification.permission === 'default') {
        void Notification.requestPermission()
      }
    }

    const onAgentChanged = (event: { operatorAlert?: AlertRaisedPayload }) => {
      if (event.operatorAlert) handler(event.operatorAlert)
    }

    let disposed = false
    let replaying = false
    let replayRequested = false
    const replay = async () => {
      if (disposed) return
      if (replaying) {
        replayRequested = true
        return
      }
      replaying = true
      try {
        let after: string | undefined
        do {
          const query = after ? `?after=${encodeURIComponent(after)}` : ''
          const page: AlertRaisedPayload[] = await apiGet('/channels/operator-alerts' + query)
          if (disposed) return
          page.forEach(handler)
          after = page.length === OPERATOR_ALERTS_PAGE_SIZE ? page.at(-1)?.id : undefined
        } while (after)
      } catch {
        // The next connection or focus event can replay the open incidents.
      } finally {
        replaying = false
        if (replayRequested && !disposed) {
          replayRequested = false
          void replay()
        }
      }
    }

    const onFocus = () => { void replay() }
    const unsubscribe = useConnectionStore.subscribe((state, previous) => {
      if (state.status === 'reconnecting' && previous.status !== 'reconnecting') void replay()
    })
    connection.on('AlertRaised', handler)
    connection.on('AgentChanged', onAgentChanged)
    window.addEventListener('focus', onFocus)
    if (useConnectionStore.getState().status === 'connected') void replay()
    return () => {
      disposed = true
      unsubscribe()
      window.removeEventListener('focus', onFocus)
      connection.off('AlertRaised', handler)
      connection.off('AgentChanged', onAgentChanged)
    }
  }, [connectionRef])
}
