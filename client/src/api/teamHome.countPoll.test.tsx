import { focusManager } from '@tanstack/react-query'
import { HttpResponse, http } from 'msw'
import { afterEach, describe, expect, it, vi } from 'vitest'
import { server } from '../test/mocks/server'
import { renderHookWithProviders, waitFor } from '../test/utils'
import { NEEDS_ME_COUNT_POLL_MS, useNeedsMeCount } from './teamHome'

// CARD-2940: no hub event refreshes the count, so without a background read a hidden tab could never raise its notice.
describe('the Needs me count in a hidden tab', () => {
  afterEach(() => {
    vi.unstubAllGlobals()
    focusManager.setFocused(undefined)
  })

  function options(permission: NotificationPermission) {
    vi.stubGlobal('Notification', Object.assign(function Notification() {}, { permission }))
    server.use(http.get('/api/needs-me/count', () => HttpResponse.json({ count: 0, ids: [], newest: [] })))
    const view = renderHookWithProviders(() => useNeedsMeCount('None:a'))
    const observer = () => view.queryClient.getQueryCache().find({ queryKey: ['team-home', 'needs-me-count', 'None:a'] })!.observers[0]
    return { view, observer }
  }

  it('keeps being read every 60 s while notices are on', async () => {
    const { view, observer } = options('granted')
    await waitFor(() => expect(view.result.current.isSuccess).toBe(true))
    const opts = observer().options as { refetchIntervalInBackground?: boolean; refetchInterval: (q: unknown) => number }
    expect(opts.refetchIntervalInBackground).toBe(true)
    expect(opts.refetchInterval(undefined)).toBe(NEEDS_ME_COUNT_POLL_MS.visible)
    focusManager.setFocused(false)
    expect(opts.refetchInterval(undefined)).toBe(NEEDS_ME_COUNT_POLL_MS.hidden)
    expect(NEEDS_ME_COUNT_POLL_MS).toEqual({ visible: 30_000, hidden: 60_000 })
  })

  it('reads nothing in a hidden tab without notices', async () => {
    const { view, observer } = options('default')
    await waitFor(() => expect(view.result.current.isSuccess).toBe(true))
    expect((observer().options as { refetchIntervalInBackground?: boolean }).refetchIntervalInBackground).toBe(false)
  })
})
