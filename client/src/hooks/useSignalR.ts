import { useEffect, useRef } from 'react'
import {
  HubConnection,
  HubConnectionBuilder,
  HubConnectionState,
  LogLevel,
  type RetryContext,
} from '@microsoft/signalr'
import { useConnectionStore } from '../stores/connectionStore'

const SIGNALR_HUB_URL = '/hubs/antiphon'

/**
 * CARD-2940: the pauses between attempts after the connection is lost, then the last one for as long as it takes. The last
 * pause is the longest a visible page waits after the server is back (about 30 s). Before, every page retried every 5 s for
 * ever, hidden or not: 9 requests a minute per tab (docs/investigations/2027-01-02-card-2940-open-page-census.md).
 */
export const HUB_RETRY_MS = [0, 2_000, 5_000, 10_000, 30_000] as const

export function hubRetryDelay(attempt: number): number {
  return HUB_RETRY_MS[Math.min(attempt, HUB_RETRY_MS.length - 1)]
}

/** A hidden tab or a machine without network does not try at all; becoming visible or online again tries at once. */
function mayTry(): boolean {
  return document.visibilityState !== 'hidden' && navigator.onLine !== false
}

function createConnection() {
  return new HubConnectionBuilder()
    .withUrl(SIGNALR_HUB_URL)
    // null gives the reconnect up (onclose); the loop below waits for the tab or the network to come back.
    .withAutomaticReconnect({
      nextRetryDelayInMilliseconds: (context: RetryContext) => (mayTry() ? hubRetryDelay(context.previousRetryCount) : null),
    })
    .configureLogging(LogLevel.Warning)
    .build()
}

/**
 * Manages the SignalR connection lifecycle (connect, reconnect, disconnect) and updates connectionStore status.
 * After a loss it tries again with growing pauses (HUB_RETRY_MS), never in a hidden tab or offline, and at once when
 * the tab becomes visible or the network returns, so the connection recovers after a server restart without a refresh.
 */
export function useSignalR() {
  const connectionRef = useRef<HubConnection | null>(null)
  const setStatus = useConnectionStore((s) => s.setStatus)

  if (connectionRef.current === null) {
    connectionRef.current = createConnection()
  }

  useEffect(() => {
    // Per-effect-run cancellation flag. Using a local (not a shared ref) means a
    // stale promise resolving after StrictMode's unmount/remount can't touch the
    // live run — it only sees its own run's `cancelled`.
    let cancelled = false
    let retryTimer: ReturnType<typeof setTimeout> | null = null
    let attempts = 0
    let restartNow = false
    const connection = connectionRef.current!

    const clearRetry = () => {
      if (retryTimer) clearTimeout(retryTimer)
      retryTimer = null
    }

    const scheduleRetry = () => {
      clearRetry()
      if (cancelled || !mayTry()) return
      retryTimer = setTimeout(tryStart, hubRetryDelay(attempts))
      attempts++
    }

    const tryStart = () => {
      retryTimer = null
      if (cancelled) return
      // StrictMode may remount while a prior stop() is still in flight. start()
      // throws unless the connection is fully Disconnected, so wait it out.
      if (connection.state !== HubConnectionState.Disconnected) {
        retryTimer = setTimeout(tryStart, 100)
        return
      }
      if (!mayTry()) return
      setStatus('connecting')
      connection
        .start()
        .then(() => {
          if (cancelled) {
            // Cleanup ran during negotiation; stop the now-open connection.
            void connection.stop()
            return
          }
          attempts = 0
          setStatus('connected')
        })
        .catch(() => {
          if (!cancelled) {
            setStatus('disconnected')
            scheduleRetry()
          }
        })
    }

    // The tab became visible or the network returned: try at once, also in the middle of a reconnect's long pause.
    const tryNow = () => {
      if (cancelled || !mayTry()) return
      if (connection.state === HubConnectionState.Disconnected) {
        clearRetry()
        attempts = 0
        tryStart()
      } else if (connection.state === HubConnectionState.Reconnecting) {
        restartNow = true
        void connection.stop()
      }
    }
    const onVisibility = () => {
      if (document.visibilityState === 'visible') tryNow()
    }
    document.addEventListener('visibilitychange', onVisibility)
    window.addEventListener('online', tryNow)

    connection.onreconnecting(() => {
      if (!cancelled) setStatus('reconnecting')
    })

    connection.onreconnected(() => {
      attempts = 0
      if (!cancelled) setStatus('connected')
    })

    connection.onclose(() => {
      if (cancelled) return
      setStatus('disconnected')
      if (restartNow) {
        restartNow = false
        attempts = 0
        clearRetry()
        tryStart()
        return
      }
      // The reconnect already waited its ladder (or gave up because the tab was hidden): carry on at the longest pause.
      attempts = HUB_RETRY_MS.length - 1
      scheduleRetry()
    })

    tryStart()

    return () => {
      cancelled = true
      clearRetry()
      document.removeEventListener('visibilitychange', onVisibility)
      window.removeEventListener('online', tryNow)
      if (connection.state !== HubConnectionState.Disconnected) {
        void connection.stop()
      }
    }
  }, [setStatus])

  return connectionRef
}
