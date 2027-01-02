import { QueryClient, QueryObserver } from '@tanstack/react-query'
import { HttpResponse, http } from 'msw'
import { describe, expect, it, vi } from 'vitest'
import { server } from '../test/mocks/server'
import { act, renderHookWithProviders, waitFor } from '../test/utils'
import { useAgentList, useUpdateAgent } from './agents'
import { refreshShared } from './sharedRefresh'

// CARD-2933 review after landing: hub events and the pages' own actions share one refresh, so neither cancels a running read.
describe('refreshShared', () => {
  it('never cancels a running read, and every ask meanwhile shares one follow-up', async () => {
    const client = new QueryClient({ defaultOptions: { queries: { retry: false } } })
    // The running read is a refetch (a poll): the list already has an answer, as on every page after the first load.
    client.setQueryData(['agents', 'list'], 0)
    const signals: AbortSignal[] = []
    const releases: Array<() => void> = []
    const observer = new QueryObserver(client, {
      queryKey: ['agents', 'list'],
      queryFn: ({ signal }) => {
        signals.push(signal)
        const read = signals.length
        return new Promise<number>((resolve) => releases.push(() => resolve(read)))
      },
    })
    const unsubscribe = observer.subscribe(() => {})
    await vi.waitFor(() => expect(signals).toHaveLength(1))

    void refreshShared(client, ['agents', 'list'])
    void refreshShared(client, ['agents', 'list'])
    void refreshShared(client, ['agents'])
    releases[0]()
    await vi.waitFor(() => expect(signals).toHaveLength(2))
    releases[1]()
    await vi.waitFor(() => expect(client.getQueryData(['agents', 'list'])).toBe(2))

    expect(signals.map((signal) => signal.aborted)).toEqual([false, false])
    unsubscribe()
  })

  it("an agent edit leaves the list's running read alone and reads once more after it", async () => {
    let release = () => {}
    const held = new Promise<void>((resolve) => { release = resolve })
    const reads: Request[] = []
    server.use(
      http.get('/api/agents', async ({ request }) => {
        reads.push(request)
        if (reads.length === 2) await held
        return HttpResponse.json([])
      }),
      http.patch('/api/agents/a1', () => HttpResponse.json({ id: 'a1', name: 'renamed' })),
    )
    const { result } = renderHookWithProviders(() => ({ list: useAgentList(), update: useUpdateAgent('a1') }))
    await waitFor(() => expect(result.current.list.isSuccess).toBe(true))
    // A poll is running when the edit lands.
    void result.current.list.refetch()
    await waitFor(() => expect(reads).toHaveLength(2))

    await act(() => result.current.update.mutateAsync({ name: 'renamed' } as Parameters<typeof result.current.update.mutateAsync>[0]))
    expect(reads[1].signal.aborted).toBe(false)
    release()

    await waitFor(() => expect(reads).toHaveLength(3))
    expect(reads[1].signal.aborted).toBe(false)
  })
})
