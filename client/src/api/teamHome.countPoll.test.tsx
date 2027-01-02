import { QueryClient, QueryClientProvider, focusManager } from '@tanstack/react-query'
import { renderHook } from '@testing-library/react'
import { createElement, type ReactNode } from 'react'
import { HttpResponse, http } from 'msw'
import { afterEach, describe, expect, it, vi } from 'vitest'
import { server } from '../test/mocks/server'
import { renderHookWithProviders, waitFor } from '../test/utils'
import { NEEDS_ME_COUNT_POLL_MS, teamHomeKeys, useNeedsMeCount, type NeedsMeDto } from './teamHome'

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

// CARD-2940: the phone home and attention already read the Me list every 30 s; the header took the same count again.
describe('the Needs me count beside a fresh Me list', () => {
  const item = (id: string, since: string) => ({ id, title: `title ${id}`, link: `/x/${id}`, since, detail: null })
  const list = (login: string): NeedsMeDto =>
    ({
      login, displayName: null, isOperator: false, teams: [], lens: 'me', fleet: null, count: 2,
      generatedAt: '2027-01-02T08:00:00Z',
      items: [item('a', '2027-01-02T07:00:00Z'), item('b', '2027-01-02T07:30:00Z')],
    }) as unknown as NeedsMeDto

  function render(login: string, prepare?: (client: QueryClient) => void) {
    let requests = 0
    server.use(
      http.get('/api/needs-me/count', () => {
        requests++
        return HttpResponse.json({ count: 9, ids: ['server'], newest: [] })
      }),
    )
    const client = new QueryClient({ defaultOptions: { queries: { retry: false } } })
    client.setQueryData(teamHomeKeys.needs('me'), list(login))
    prepare?.(client)
    const view = renderHook(() => useNeedsMeCount('Header:me'), {
      wrapper: ({ children }: { children: ReactNode }) => createElement(QueryClientProvider, { client }, children),
    })
    return { view, requests: () => requests }
  }

  it('takes count, ids and the newest from the list and asks the server nothing', async () => {
    const { view, requests } = render('me')
    await waitFor(() => expect(view.result.current.isSuccess).toBe(true))
    expect(view.result.current.data).toEqual({
      count: 2,
      ids: ['a', 'b'],
      newest: [
        { id: 'b', title: 'title b', link: '/x/b', since: '2027-01-02T07:30:00Z' },
        { id: 'a', title: 'title a', link: '/x/a', since: '2027-01-02T07:00:00Z' },
      ],
    })
    expect(requests()).toBe(0)
  })

  it('asks the server when the list is for another login', async () => {
    const { view, requests } = render('someone-else')
    await waitFor(() => expect(view.result.current.isSuccess).toBe(true))
    expect(view.result.current.data?.count).toBe(9)
    expect(requests()).toBe(1)
  })

  it('asks the server when the list was invalidated (an action refreshes both)', async () => {
    const { view, requests } = render('me', (client) => {
      void client.invalidateQueries({ queryKey: teamHomeKeys.needs('me'), refetchType: 'none' })
    })
    await waitFor(() => expect(view.result.current.isSuccess).toBe(true))
    expect(view.result.current.data?.count).toBe(9)
    expect(requests()).toBe(1)
  })
})
