import { afterEach, describe, expect, it } from 'vitest'
import { act, renderHookWithProviders } from '../test/utils'
import { readUrlEnum, readUrlFlag, readUrlList, useUrlEnum, useUrlFlag, useUrlText } from './useUrlState'

afterEach(() => window.history.replaceState(null, '', '/'))

describe('URL view state (GitHub #265)', () => {
  it('reads defaults for missing or unreadable values, so old and hand-edited links keep working', () => {
    const params = new URLSearchParams('a=1&b=false&c=maybe&mode=sideways&list=x,,y,zz')
    expect([readUrlFlag(params, 'a'), readUrlFlag(params, 'b', true), readUrlFlag(params, 'c'), readUrlFlag(params, 'missing', true)])
      .toEqual([true, false, false, true])
    expect(readUrlEnum(params, 'mode', ['tree', 'waterfall'] as const, 'tree')).toBe('tree')
    expect(readUrlList(params, 'list')).toEqual(['x', 'y', 'zz'])
    expect(readUrlList(params, 'list', ['x', 'y'])).toEqual(['x', 'y'])
  })

  it('writes only what differs from the default, replacing the history entry', () => {
    window.history.replaceState(null, '', '/page?tab=trace')
    const before = window.history.length
    const { result } = renderHookWithProviders(() => ({
      sessions: useUrlFlag('sessions'),
      shown: useUrlFlag('shown', true),
      view: useUrlEnum('view', ['tree', 'waterfall'] as const, 'tree'),
      q: useUrlText('q'),
    }))
    act(() => result.current.sessions[1](true))
    act(() => result.current.shown[1](false))
    act(() => result.current.view[1]('waterfall'))
    act(() => result.current.q[1]('lease store'))
    const params = new URLSearchParams(window.location.search)
    expect(Object.fromEntries(params)).toEqual({ tab: 'trace', sessions: '1', shown: '0', view: 'waterfall', q: 'lease store' })
    expect([result.current.sessions[0], result.current.shown[0], result.current.view[0], result.current.q[0]])
      .toEqual([true, false, 'waterfall', 'lease store'])

    act(() => result.current.sessions[1](false))
    act(() => result.current.shown[1](true))
    act(() => result.current.view[1]('tree'))
    act(() => result.current.q[1](''))
    expect(window.location.search).toBe('?tab=trace')
    expect(window.history.length).toBe(before)
  })
})
