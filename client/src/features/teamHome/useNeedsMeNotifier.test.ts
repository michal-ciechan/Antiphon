import { renderHook } from '@testing-library/react'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { useNeedsMeNotifier } from './useNeedsMeNotifier'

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
})
