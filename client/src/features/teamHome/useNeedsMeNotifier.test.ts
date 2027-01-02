import { renderHook } from '@testing-library/react'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { NOTICE_QUIET_AFTER_MS, useNeedsMeNotifier } from './useNeedsMeNotifier'

describe('CARD-2933 the Needs me notice', () => {
  const shown = vi.fn()
  beforeEach(() => {
    shown.mockClear()
    vi.stubGlobal('Notification', Object.assign(function Notification(title: string) { shown(title) }, { permission: 'granted' }))
    Object.defineProperty(document, 'hidden', { configurable: true, get: () => true })
  })
  afterEach(() => {
    vi.unstubAllGlobals()
    Object.defineProperty(document, 'hidden', { configurable: true, get: () => false })
  })

  it('a new item in a hidden tab raises a notice', async () => {
    const { rerender } = renderHook(({ ids }) => useNeedsMeNotifier(ids, 'Newest', '/'), { initialProps: { ids: ['gate:a'] as string[] | null } })
    rerender({ ids: ['gate:a', 'gate:b'] })
    await vi.waitFor(() => expect(shown).toHaveBeenCalledTimes(1))
  })

  it('after the count is dropped (another viewer) the next count is the baseline, and only later items notify', async () => {
    const { rerender } = renderHook(({ ids }) => useNeedsMeNotifier(ids, 'Newest', '/'), { initialProps: { ids: ['gate:a'] as string[] | null } })
    rerender({ ids: null })
    rerender({ ids: ['gate:x', 'gate:y'] })
    await Promise.resolve()
    expect(shown).not.toHaveBeenCalled()
    rerender({ ids: ['gate:x', 'gate:y', 'gate:z'] })
    await vi.waitFor(() => expect(shown).toHaveBeenCalledTimes(1))
  })

  it("another viewer's stored count is a new baseline even though the ids never pass through null (CARD-2933 review 2)", async () => {
    const { rerender } = renderHook(({ ids, viewer }) => useNeedsMeNotifier(ids, 'Newest', '/', viewer),
      { initialProps: { ids: ['gate:a'] as string[] | null, viewer: 'None:a' } })
    rerender({ ids: ['gate:x', 'gate:y'], viewer: 'None:b' })
    await Promise.resolve()
    expect(shown).not.toHaveBeenCalled()
    rerender({ ids: ['gate:x', 'gate:y', 'gate:z'], viewer: 'None:b' })
    await vi.waitFor(() => expect(shown).toHaveBeenCalledTimes(1))
  })

  // CARD-2940: the count now keeps being read in a hidden tab, so the notice really fires; these keep it to one per entry.
  type Props = { ids: string[] | null; readAt?: number }
  const mount = (initial: Props) =>
    renderHook(({ ids, readAt }: Props) => useNeedsMeNotifier(ids, 'Newest', '/', 'None:a', readAt), { initialProps: initial })
  const minute = 60_000

  it('a read a minute after the last one notifies about a new item', async () => {
    const { rerender } = mount({ ids: ['gate:a'], readAt: 0 })
    rerender({ ids: ['gate:a', 'gate:b'], readAt: minute })
    await vi.waitFor(() => expect(shown).toHaveBeenCalledTimes(1))
  })

  it('the first read after a long pause sets the baseline quietly, and only later items notify', async () => {
    const { rerender } = mount({ ids: ['gate:a'], readAt: 0 })
    rerender({ ids: ['gate:a', 'gate:b', 'gate:c', 'gate:d'], readAt: NOTICE_QUIET_AFTER_MS + minute })
    await Promise.resolve()
    expect(shown).not.toHaveBeenCalled()
    rerender({ ids: ['gate:a', 'gate:b', 'gate:c', 'gate:d', 'gate:e'], readAt: NOTICE_QUIET_AFTER_MS + 2 * minute })
    await vi.waitFor(() => expect(shown).toHaveBeenCalledTimes(1))
  })

  it('unchanged reads keep the baseline fresh, so a change after a quiet quarter of an hour still notifies', async () => {
    const ids = ['gate:a']
    const { rerender } = mount({ ids, readAt: 0 })
    for (let m = 1; m <= 15; m++) rerender({ ids, readAt: m * minute })
    rerender({ ids: ['gate:a', 'gate:b'], readAt: 16 * minute })
    await vi.waitFor(() => expect(shown).toHaveBeenCalledTimes(1))
  })

  it('a browser subscribed to Web Push gets the entry from the server only', async () => {
    const showNotification = vi.fn()
    let subscription: object | null = {}
    vi.stubGlobal('navigator', Object.assign(Object.create(navigator), {
      serviceWorker: { getRegistration: async () => ({ showNotification, pushManager: { getSubscription: async () => subscription } }) },
    }))
    const { rerender } = mount({ ids: ['gate:a'], readAt: 0 })
    rerender({ ids: ['gate:a', 'gate:b'], readAt: minute })
    await new Promise((resolve) => setTimeout(resolve, 20))
    expect(showNotification).not.toHaveBeenCalled()
    expect(shown).not.toHaveBeenCalled()

    subscription = null
    rerender({ ids: ['gate:a', 'gate:b', 'gate:c'], readAt: 2 * minute })
    await vi.waitFor(() => expect(showNotification).toHaveBeenCalledTimes(1))
    expect(showNotification.mock.calls[0][1]).toMatchObject({ tag: 'needs-me' })
  })
})
