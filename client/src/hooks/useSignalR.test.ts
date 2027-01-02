import { renderHook } from '@testing-library/react'
import { act } from 'react'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import type { RetryContext } from '@microsoft/signalr'

// CARD-2940: the hub tries again with growing pauses, never in a hidden tab or offline, and at once when either comes back.
type Fake = {
  state: string
  start: ReturnType<typeof vi.fn>
  stop: ReturnType<typeof vi.fn>
  close?: () => void
  reconnecting?: () => void
  reconnected?: () => void
}
type Policy = { nextRetryDelayInMilliseconds: (context: RetryContext) => number | null }
const fake = vi.hoisted(() => ({ connection: null as unknown as Fake, policy: null as Policy | null, serverUp: false, startedAt: [] as number[], t0: 0 }))

vi.mock('@microsoft/signalr', async (importOriginal) => {
  const actual = await importOriginal<typeof import('@microsoft/signalr')>()
  class HubConnectionBuilder {
    withUrl() { return this }
    withAutomaticReconnect(policy: Policy) { fake.policy = policy; return this }
    configureLogging() { return this }
    build() {
      const connection: Fake = {
        state: actual.HubConnectionState.Disconnected,
        start: vi.fn(() => {
          fake.startedAt.push(Date.now() - fake.t0)
          if (fake.serverUp) {
            connection.state = actual.HubConnectionState.Connected
            return Promise.resolve()
          }
          return Promise.reject(new Error('refused'))
        }),
        stop: vi.fn(async () => {
          connection.state = actual.HubConnectionState.Disconnected
          connection.close?.()
        }),
      }
      Object.assign(connection, {
        onclose: (cb: () => void) => { connection.close = cb },
        onreconnecting: (cb: () => void) => { connection.reconnecting = cb },
        onreconnected: (cb: () => void) => { connection.reconnected = cb },
      })
      fake.connection = connection
      return connection
    }
  }
  return { ...actual, HubConnectionBuilder }
})

const { useSignalR, HUB_RETRY_MS, hubRetryDelay } = await import('./useSignalR')
const { useConnectionStore } = await import('../stores/connectionStore')

let hidden = false
let online = true

beforeEach(() => {
  vi.useFakeTimers()
  hidden = false
  online = true
  fake.serverUp = false
  fake.startedAt = []
  fake.t0 = Date.now()
  vi.spyOn(document, 'visibilityState', 'get').mockImplementation(() => (hidden ? 'hidden' : 'visible'))
  vi.spyOn(navigator, 'onLine', 'get').mockImplementation(() => online)
})

afterEach(() => {
  vi.useRealTimers()
  vi.restoreAllMocks()
  useConnectionStore.getState().setStatus('disconnected')
})

const mount = () => renderHook(() => useSignalR())
const advance = (ms: number) => act(async () => { await vi.advanceTimersByTimeAsync(ms) })
const startsAfter = (t: number) => fake.startedAt.filter((at) => at > t).length

describe('useSignalR retry', () => {
  it('a failing start climbs the ladder, 0, 2, 5, 10 s, then every 30 s, instead of every 5 s', async () => {
    const view = mount()
    await advance(120_000)
    // Mount, then the pauses 0, 2, 5, 10, 30, 30, 30 s.
    expect(fake.startedAt).toEqual([0, 0, 2_000, 7_000, 17_000, 47_000, 77_000, 107_000])
    expect(HUB_RETRY_MS).toEqual([0, 2_000, 5_000, 10_000, 30_000])
    expect([0, 1, 2, 3, 4, 9].map(hubRetryDelay)).toEqual([0, 2_000, 5_000, 10_000, 30_000, 30_000])
    view.unmount()
  })

  it('after a reconnect gives up, it carries on every 30 s', async () => {
    fake.serverUp = true
    const view = mount()
    await advance(0)
    fake.serverUp = false
    fake.connection.state = 'Disconnected'
    const lost = Date.now() - fake.t0
    await act(async () => { fake.connection.close?.() })
    await advance(120_000)
    expect(startsAfter(lost)).toBe(4)
    view.unmount()
  })

  it('the reconnect asks nothing while the tab is hidden or the machine is offline', () => {
    const view = mount()
    const next = (previousRetryCount: number) =>
      fake.policy!.nextRetryDelayInMilliseconds({ previousRetryCount, elapsedMilliseconds: 0, retryReason: new Error('x') })
    expect(next(0)).toBe(0)
    expect(next(3)).toBe(10_000)
    expect(next(12)).toBe(30_000)
    hidden = true
    expect(next(1)).toBeNull()
    hidden = false
    online = false
    expect(next(1)).toBeNull()
    view.unmount()
  })

  it('a hidden tab does not try at all, and tries at once when it becomes visible', async () => {
    hidden = true
    const view = mount()
    await advance(10 * 60_000)
    expect(fake.startedAt).toEqual([])

    fake.serverUp = true
    hidden = false
    await act(async () => { document.dispatchEvent(new Event('visibilitychange')) })
    expect(fake.startedAt).toHaveLength(1)
    expect(useConnectionStore.getState().status).toBe('connected')
    view.unmount()
  })

  it('a tab hidden after a failure stops trying', async () => {
    const view = mount()
    await advance(8_000)
    const before = fake.startedAt.length
    hidden = true
    await act(async () => { document.dispatchEvent(new Event('visibilitychange')) })
    await advance(10 * 60_000)
    // At most the attempt already waiting when the tab was hidden.
    expect(fake.startedAt.length - before).toBeLessThanOrEqual(1)
    view.unmount()
  })

  it('an offline machine does not try, and tries at once when the network returns', async () => {
    online = false
    const view = mount()
    await advance(5 * 60_000)
    expect(fake.startedAt).toEqual([])

    online = true
    fake.serverUp = true
    await act(async () => { window.dispatchEvent(new Event('online')) })
    expect(fake.startedAt).toHaveLength(1)
    expect(useConnectionStore.getState().status).toBe('connected')
    view.unmount()
  })

  it('becoming visible in the middle of a reconnect pause restarts at once', async () => {
    fake.serverUp = true
    const view = mount()
    await advance(0)
    fake.connection.state = 'Reconnecting'
    await act(async () => { fake.connection.reconnecting?.() })
    const before = fake.startedAt.length
    await act(async () => { document.dispatchEvent(new Event('visibilitychange')) })
    expect(fake.connection.stop).toHaveBeenCalled()
    expect(fake.startedAt.length - before).toBe(1)
    expect(useConnectionStore.getState().status).toBe('connected')
    view.unmount()
  })

  it('a visible page is connected again within 30 s of the server coming back, however long it was away', async () => {
    const view = mount()
    await advance(17 * 60_000 + 4_321)
    fake.serverUp = true
    const back = Date.now()
    while (useConnectionStore.getState().status !== 'connected') await advance(1_000)
    expect(Date.now() - back).toBeLessThanOrEqual(30_000)
    view.unmount()
  })
})
