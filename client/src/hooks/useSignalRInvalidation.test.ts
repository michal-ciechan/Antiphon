import { focusManager, useQuery } from '@tanstack/react-query'
import type { HubConnection } from '@microsoft/signalr'
import { act, waitFor } from '@testing-library/react'
import { HttpResponse, http } from 'msw'
import { server } from '../test/mocks/server'
import { useCardFileStatus, usePrivateNotes } from '../api/cardFiles'
import { agentTaskKeys, usePipeline, type AgentTaskPipelineDto } from '../api/agentTasks'
import { useAttention } from '../api/attention'
import { dispatchConcurrencyKeys } from '../api/dispatchConcurrency'
import { boardKeys, useCard, type CardDto } from '../api/boards'
import { expect, it, vi } from 'vitest'
import { renderHookWithProviders } from '../test/utils'
import { useSignalRInvalidation } from './useSignalRInvalidation'

it('runner default changes invalidate the settings queries', () => {
  const callbacks = new Map<string, (p: object) => void>()
  const connection = { on: vi.fn((event: string, callback: (p: object) => void) => callbacks.set(event, callback)), off: vi.fn() }
  const ref = { current: connection as unknown as HubConnection }
  const view = renderHookWithProviders(() => useSignalRInvalidation(ref))
  view.queryClient.setQueryData(['runnerDefaults'], { revision: 1 })
  view.queryClient.setQueryData(['runnerDefaultRevisions'], { revisions: [] })
  act(() => callbacks.get('RunnerDefaultsChanged')!({ revision: 2 }))
  expect(view.queryClient.getQueryState(['runnerDefaults'])?.isInvalidated).toBe(true)
  expect(view.queryClient.getQueryState(['runnerDefaultRevisions'])?.isInvalidated).toBe(true)
  view.unmount()
})

it('ID events invalidate policy, projects, card and explicit notes without copying payload text', () => {
  const callbacks = new Map<string, (p: object) => void>()
  const connection = { on: vi.fn((event: string, callback: (p: object) => void) => callbacks.set(event, callback)), off: vi.fn() }
  const ref = { current: connection as unknown as HubConnection }
  const view = renderHookWithProviders(() => useSignalRInvalidation(ref))
  for (const key of [['boards', 'b1'], ['projects', 'p1'], ['card-file-status', 'b1'], ['cards', 'c1'], ['private-notes', 'c1', 'current']]) view.queryClient.setQueryData(key, { marker: 'existing' })
  act(() => callbacks.get('BoardChanged')!({ projectId: 'p1', boardId: 'b1' }))
  expect(view.queryClient.getQueryState(['projects', 'p1'])?.isInvalidated).toBe(true)
  expect(view.queryClient.getQueryState(['card-file-status', 'b1'])?.isInvalidated).toBe(true)
  act(() => callbacks.get('CardChanged')!({ cardId: 'c1', boardId: 'b1' }))
  expect(view.queryClient.getQueryState(['private-notes', 'c1', 'current'])?.isInvalidated).toBe(true)
  expect(view.queryClient.getQueryState(['cards', 'c1'])?.isInvalidated).toBe(true)
  expect(view.queryClient.getQueryData(['boards', 'b1'])).toEqual({ marker: 'existing' })
  view.unmount()
  expect(connection.off).toHaveBeenCalled()
})

it('mounted policy and explicit notes refetch after ID-only events', async () => {
  const callbacks = new Map<string, (p: object) => void>()
  const ref = { current: { on: (name: string, fn: (p: object) => void) => callbacks.set(name, fn), off: vi.fn() } as unknown as HubConnection }
  let version = 1
  server.use(http.get('/api/boards/b1/card-files/status', () => HttpResponse.json({ syncCardFiles: version === 2 })),
    http.get('/api/cards/c1/private-notes', () => HttpResponse.json({ cardId: 'c1', privateNotes: `C408_NOTE_${version}` })))
  const view = renderHookWithProviders(() => {
    useSignalRInvalidation(ref)
    return { policy: useCardFileStatus('b1'), notes: usePrivateNotes('c1', true) }
  })
  await waitFor(() => expect(view.result.current.notes.data?.privateNotes).toBe('C408_NOTE_1'))
  expect(view.result.current.policy.data?.syncCardFiles).toBe(false)
  version = 2
  act(() => callbacks.get('BoardChanged')!({ projectId: 'p1' }))
  act(() => callbacks.get('CardChanged')!({ boardId: 'b1', cardId: 'c1' }))
  await waitFor(() => expect(view.result.current.policy.data?.syncCardFiles).toBe(true))
  await waitFor(() => expect(view.result.current.notes.data?.privateNotes).toBe('C408_NOTE_2'))
  expect(view.queryClient.getQueryCache().getAll().filter(q => q.queryKey[0] !== 'private-notes').map(q => q.state.data).some(data => JSON.stringify(data).includes('C408_NOTE'))).toBe(false)
})

it('C557 CardChanged invalidates pipeline and preserves existing keys', () => {
  const callbacks = new Map<string, (p: object) => void>()
  const connection = { on: vi.fn((event: string, callback: (p: object) => void) => callbacks.set(event, callback)), off: vi.fn() }
  const ref = { current: connection as unknown as HubConnection }
  const view = renderHookWithProviders(() => useSignalRInvalidation(ref))
  for (const key of [agentTaskKeys.pipeline(), ['cards', 'c1'], ['boards', 'b1'], ['unrelated']]) {
    view.queryClient.setQueryData(key, { value: 1 })
  }
  act(() => callbacks.get('CardChanged')!({ cardId: 'c1', boardId: 'b1' }))
  expect(view.queryClient.getQueryState(agentTaskKeys.pipeline())?.isInvalidated).toBe(true)
  expect(view.queryClient.getQueryState(['cards', 'c1'])?.isInvalidated).toBe(true)
  expect(view.queryClient.getQueryState(['boards', 'b1'])?.isInvalidated).toBe(true)
  expect(view.queryClient.getQueryState(['unrelated'])?.isInvalidated).toBe(false)
  view.unmount()
  expect(connection.off).toHaveBeenCalled()
})

it('C1256 CardChanged invalidates the changed card detail and no other card detail', () => {
  const callbacks = new Map<string, (p: object) => void>()
  const connection = { on: vi.fn((event: string, callback: (p: object) => void) => callbacks.set(event, callback)), off: vi.fn() }
  const ref = { current: connection as unknown as HubConnection }
  const view = renderHookWithProviders(() => useSignalRInvalidation(ref))
  view.queryClient.setQueryData(boardKeys.card('c1'), { concurrencyToken: 'token-1' })
  view.queryClient.setQueryData(boardKeys.card('c2'), { concurrencyToken: 'token-9' })
  act(() => callbacks.get('CardChanged')!({ cardId: 'c1', boardId: 'b1' }))
  expect(view.queryClient.getQueryState(boardKeys.card('c1'))?.isInvalidated).toBe(true)
  expect(view.queryClient.getQueryState(boardKeys.card('c2'))?.isInvalidated).toBe(false)
  view.unmount()
})

it('C1256 a mounted full card refetches after CardChanged and carries the new token', async () => {
  const callbacks = new Map<string, (p: object) => void>()
  const ref = { current: { on: (name: string, fn: (p: object) => void) => callbacks.set(name, fn), off: vi.fn() } as unknown as HubConnection }
  let token = 'token-1'
  server.use(http.get('/api/cards/c1', () => HttpResponse.json({ id: 'c1', concurrencyToken: token } as Partial<CardDto>)))
  const view = renderHookWithProviders(() => {
    useSignalRInvalidation(ref)
    return useCard('c1')
  })
  await waitFor(() => expect(view.result.current.data?.concurrencyToken).toBe('token-1'))
  token = 'token-2'
  act(() => callbacks.get('CardChanged')!({ boardId: 'b1', cardId: 'c1' }))
  await waitFor(() => expect(view.result.current.data?.concurrencyToken).toBe('token-2'))
  view.unmount()
})

it('C557 mounted pipeline refetches after CardChanged', async () => {
  const callbacks = new Map<string, (p: object) => void>()
  const ref = { current: { on: (name: string, fn: (p: object) => void) => callbacks.set(name, fn), off: vi.fn() } as unknown as HubConnection }
  let version = 1
  const dto = (n: number): AgentTaskPipelineDto => ({
    asOf: '2026-09-27T12:00:00Z', recommendationsAreAdvisory: true,
    maxConcurrentTasks: 2, inFlightAgainstCap: 0, stages: [],
    investigateBacklog: { total: n, items: [{ cardId: `c${n}`, boardId: 'b1', identifier: 'CARD-0557',
      title: 'Rank changed', rank: n, position: null }] },
  })
  server.use(http.get('/api/agent-tasks/pipeline', () => HttpResponse.json(dto(version))))
  const view = renderHookWithProviders(() => {
    useSignalRInvalidation(ref)
    return usePipeline()
  })
  view.queryClient.setQueryData(['unrelated'], 'kept')
  await waitFor(() => expect(view.result.current.data?.investigateBacklog.items[0].rank).toBe(1))
  version = 2
  const before = Date.now()
  act(() => callbacks.get('CardChanged')!({ boardId: 'b1', cardId: 'c1' }))
  await waitFor(() => expect(view.result.current.data?.investigateBacklog).toMatchObject({ total: 2, items: [{ rank: 2 }] }), { timeout: 2000 })
  expect(Date.now() - before).toBeLessThan(2000)
  expect(view.queryClient.getQueryData(['unrelated'])).toBe('kept')
  view.unmount()
})

it('C506 V07 changed-event', () => {
  const callbacks = new Map<string, (p: object) => void>()
  const connection = { on: vi.fn((event: string, callback: (p: object) => void) => callbacks.set(event, callback)), off: vi.fn() }
  const ref = { current: connection as unknown as HubConnection }
  const view = renderHookWithProviders(() => useSignalRInvalidation(ref))
  const P = '05060000-0000-4000-8000-000000000001'
  const concurrencyKeys = [
    dispatchConcurrencyKeys.scope(null),
    dispatchConcurrencyKeys.scope(P),
    dispatchConcurrencyKeys.revisions(null),
    dispatchConcurrencyKeys.revisions(P),
  ]
  for (const key of [...concurrencyKeys, agentTaskKeys.pipeline()]) view.queryClient.setQueryData(key, { marker: 'saved' })
  view.queryClient.setQueryData(['unrelated'], 'kept')
  view.queryClient.setQueryData(['runnerDefaults'], { revision: 1 })
  act(() => callbacks.get('DispatchConcurrencyChanged')!({ scope: P, revision: 5, globalRevision: 8, projectRevision: 5 }))
  for (const key of concurrencyKeys) expect(view.queryClient.getQueryState(key)?.isInvalidated).toBe(true)
  expect(view.queryClient.getQueryState(agentTaskKeys.pipeline())?.isInvalidated).toBe(true)
  // The event names a revision; it is not a settings snapshot and must not replace cached data.
  expect(view.queryClient.getQueryData(dispatchConcurrencyKeys.scope(P))).toEqual({ marker: 'saved' })
  expect(view.queryClient.getQueryState(['unrelated'])?.isInvalidated).toBe(false)
  expect(view.queryClient.getQueryData(['unrelated'])).toBe('kept')
  expect(view.queryClient.getQueryState(['runnerDefaults'])?.isInvalidated).toBe(false)
  view.unmount()
  expect(connection.off).toHaveBeenCalledWith('DispatchConcurrencyChanged', expect.any(Function))
})

it('lets each attention result arrive and queues one refresh per burst while fetching', async () => {
  const callbacks = new Map<string, (p: object) => void>()
  const ref = { current: { on: (name: string, fn: (p: object) => void) => callbacks.set(name, fn), off: vi.fn() } as unknown as HubConnection }
  const responses: Array<(value: number) => void> = []
  const view = renderHookWithProviders(() => {
    useSignalRInvalidation(ref)
    return useQuery({
      queryKey: ['attention'],
      initialData: 0,
      staleTime: 0,
      queryFn: () => new Promise<number>(resolve => responses.push(resolve)),
    })
  })
  await waitFor(() => expect(responses).toHaveLength(1))
  for (const version of [1, 2]) {
    act(() => {
      for (const event of ['CardChanged', 'AgentTaskChanged', 'AgentChanged', 'ScheduleChanged'])
        callbacks.get(event)!({})
    })
    expect(responses).toHaveLength(version)
    await act(async () => responses[version - 1](version))
    await waitFor(() => expect(view.result.current.data).toBe(version))
    expect(responses).toHaveLength(version + 1)
  }
  await act(async () => responses[2](3))
  await waitFor(() => expect(view.result.current.data).toBe(3))
  expect(responses).toHaveLength(3)
  view.unmount()
})

it('aborts a stalled attention request after 30 seconds and runs the queued refresh', async () => {
  const callbacks = new Map<string, (p: object) => void>()
  const ref = { current: { on: (name: string, fn: (p: object) => void) => callbacks.set(name, fn), off: vi.fn() } as unknown as HubConnection }
  const fresh = { items: [], generatedAt: '2026-12-28T12:00:00Z' }
  vi.useFakeTimers()
  let aborted = false
  const fetch = vi.spyOn(globalThis, 'fetch')
    .mockImplementationOnce((_url, options) => new Promise((_resolve, reject) => {
      const signal = options?.signal
      signal?.addEventListener('abort', () => {
        aborted = true
        reject(signal.reason)
      }, { once: true })
    }))
    .mockImplementation(async () => Response.json(fresh))
  const view = renderHookWithProviders(() => {
    useSignalRInvalidation(ref)
    return useAttention()
  })
  try {
    act(() => callbacks.get('AgentTaskChanged')!({}))
    await act(async () => vi.advanceTimersByTimeAsync(29_999))
    expect(fetch).toHaveBeenCalledTimes(1)
    expect(aborted).toBe(false)

    await act(async () => vi.advanceTimersByTimeAsync(1))
    expect(aborted).toBe(true)
    expect(fetch).toHaveBeenCalledTimes(2)
    expect(view.queryClient.getQueryData(['attention'])).toEqual(fresh)
  } finally {
    view.unmount()
    fetch.mockRestore()
    vi.useRealTimers()
  }
})

it('CARD-2933 SessionWorkingChanged refreshes mounted agent lists once per burst and only the matching detail', async () => {
  const callbacks = new Map<string, (p: object) => void>()
  const ref = { current: { on: (name: string, fn: (p: object) => void) => callbacks.set(name, fn), off: vi.fn() } as unknown as HubConnection }
  const responses: Array<(value: number) => void> = []
  const view = renderHookWithProviders(() => {
    useSignalRInvalidation(ref)
    return useQuery({
      queryKey: ['agents', 'list'],
      initialData: 0,
      staleTime: Infinity,
      queryFn: () => new Promise<number>(resolve => responses.push(resolve)),
    })
  })
  view.queryClient.setQueryData(['agents', 'detail', 'a1'], { id: 'a1', liveSession: { id: 's1' }, persistentSessionId: 's1' })
  view.queryClient.setQueryData(['agents', 'detail', 'a2'], { id: 'a2', liveSession: { id: 's2' }, persistentSessionId: 's2' })

  act(() => callbacks.get('SessionWorkingChanged')!({ sessionId: 's1' }))
  await waitFor(() => expect(responses).toHaveLength(1))
  expect(view.queryClient.getQueryState(['agents', 'detail', 'a1'])?.isInvalidated).toBe(true)
  expect(view.queryClient.getQueryState(['agents', 'detail', 'a2'])?.isInvalidated).toBe(false)

  // Three more edges while the read runs share one follow-up.
  act(() => {
    for (const sessionId of ['s1', 's2', 'new-session']) callbacks.get('SessionWorkingChanged')!({ sessionId })
  })
  expect(responses).toHaveLength(1)
  await act(async () => responses[0](1))
  await waitFor(() => expect(responses).toHaveLength(2))
  await act(async () => responses[1](2))
  await waitFor(() => expect(view.result.current.data).toBe(2))
  expect(responses).toHaveLength(2)
  view.unmount()
})

it('CARD-2933 review: every return to connected refreshes the agent lists once, through reconnecting or a fresh start', async () => {
  const { useConnectionStore } = await import('../stores/connectionStore')
  const ref = { current: { on: vi.fn(), off: vi.fn() } as unknown as HubConnection }
  let reads = 0
  const view = renderHookWithProviders(() => {
    useSignalRInvalidation(ref)
    return useQuery({ queryKey: ['agents', 'list'], staleTime: Infinity, queryFn: async () => ++reads })
  })
  try {
    await waitFor(() => expect(view.result.current.data).toBe(1))
    let expected = 1
    for (const path of [['reconnecting'], ['disconnected', 'connecting'], ['connecting'], ['disconnected']] as const) {
      for (const status of path) act(() => useConnectionStore.getState().setStatus(status))
      expect(reads).toBe(expected)
      act(() => useConnectionStore.getState().setStatus('connected'))
      expected++
      await waitFor(() => expect(view.result.current.data).toBe(expected))
    }
    // Staying connected (a repeated status) reads nothing more.
    act(() => useConnectionStore.getState().setStatus('connected'))
    await new Promise((resolve) => setTimeout(resolve, 20))
    expect(reads).toBe(expected)
  } finally {
    view.unmount()
    useConnectionStore.getState().setStatus('disconnected')
  }
})

it('CARD-2933 review: mixed agent events while a list read runs share one follow-up and never cancel the read', async () => {
  const callbacks = new Map<string, (p: object) => void>()
  const ref = { current: { on: (name: string, fn: (p: object) => void) => callbacks.set(name, fn), off: vi.fn() } as unknown as HubConnection }
  const responses: Array<(value: number) => void> = []
  const aborted: boolean[] = []
  const view = renderHookWithProviders(() => {
    useSignalRInvalidation(ref)
    return useQuery({
      queryKey: ['agents', 'list'],
      initialData: 0,
      staleTime: Infinity,
      queryFn: ({ signal }) => new Promise<number>((resolve) => {
        const index = responses.length
        aborted.push(false)
        signal.addEventListener('abort', () => { aborted[index] = true })
        responses.push(resolve)
      }),
    })
  })
  act(() => callbacks.get('AgentChanged')!({ agentId: 'a1' }))
  await waitFor(() => expect(responses).toHaveLength(1))
  act(() => {
    callbacks.get('SessionWorkingChanged')!({ sessionId: 's1' })
    callbacks.get('AgentQueueChanged')!({ agentId: 'a1' })
    callbacks.get('SessionFinished')!({ agentId: 'a2' })
    callbacks.get('AgentChanged')!({ agentId: 'a3' })
  })
  expect(responses).toHaveLength(1)
  expect(aborted).toEqual([false])
  await act(async () => responses[0](1))
  await waitFor(() => expect(responses).toHaveLength(2))
  await act(async () => responses[1](2))
  await waitFor(() => expect(view.result.current.data).toBe(2))
  expect(responses).toHaveLength(2)
  expect(aborted).toEqual([false, false])
  view.unmount()
})

it('CARD-2933 review: a hung agent list read is aborted after 20 s and the queued refresh runs', async () => {
  const callbacks = new Map<string, (p: object) => void>()
  const ref = { current: { on: (name: string, fn: (p: object) => void) => callbacks.set(name, fn), off: vi.fn() } as unknown as HubConnection }
  const { useAgentList, AGENT_LIST_TIMEOUT_MS } = await import('../api/agents')
  vi.useFakeTimers()
  let aborted = false
  const fetch = vi.spyOn(globalThis, 'fetch')
    .mockImplementationOnce((_url, options) => new Promise((_resolve, reject) => {
      const signal = options?.signal
      signal?.addEventListener('abort', () => {
        aborted = true
        reject(signal.reason)
      }, { once: true })
    }))
    .mockImplementation(async () => Response.json([]))
  const view = renderHookWithProviders(() => {
    useSignalRInvalidation(ref)
    return useAgentList()
  })
  try {
    await act(async () => vi.advanceTimersByTimeAsync(0))
    act(() => callbacks.get('SessionWorkingChanged')!({ sessionId: 's1' }))
    await act(async () => vi.advanceTimersByTimeAsync(AGENT_LIST_TIMEOUT_MS - 1))
    expect(fetch).toHaveBeenCalledTimes(1)
    expect(aborted).toBe(false)

    await act(async () => vi.advanceTimersByTimeAsync(1))
    expect(aborted).toBe(true)
    expect(fetch).toHaveBeenCalledTimes(2)
    expect(view.queryClient.getQueryData(['agents', 'list'])).toEqual([])
  } finally {
    view.unmount()
    fetch.mockRestore()
    vi.useRealTimers()
  }
})

// Review after landing: the janitor and the reconciliation send no agent event, so the full list (open only on request) polls as
// often as the light one, whatever the connection.
it('CARD-2933 review: both agent lists poll every 10 s, connected or not', async () => {
  const { useConnectionStore } = await import('../stores/connectionStore')
  const { useAgentList } = await import('../api/agents')
  server.use(http.get('/api/agents', () => HttpResponse.json([])))
  const interval = (view: ReturnType<typeof renderHookWithProviders>, key: readonly unknown[]) =>
    (view.queryClient.getQueryCache().find({ queryKey: key, exact: true })?.observers[0]?.options as { refetchInterval?: unknown })?.refetchInterval
  try {
    act(() => useConnectionStore.getState().setStatus('disconnected'))
    const view = renderHookWithProviders(() => {
      useAgentList()
      useAgentList({ includeStoppedWorkers: true })
    })
    expect(interval(view, ['agents', 'list'])).toBe(10_000)
    expect(interval(view, ['agents', 'list', 'with-stopped-workers'])).toBe(10_000)
    act(() => useConnectionStore.getState().setStatus('connected'))
    expect(interval(view, ['agents', 'list', 'with-stopped-workers'])).toBe(10_000)
    expect(interval(view, ['agents', 'list'])).toBe(10_000)
    view.unmount()
  } finally {
    useConnectionStore.getState().setStatus('disconnected')
  }
})

it('CARD-2940: AgentTaskChanged refreshes the layout task summary too', () => {
  const callbacks = new Map<string, (p: object) => void>()
  const ref = { current: { on: (name: string, fn: (p: object) => void) => callbacks.set(name, fn), off: vi.fn() } as unknown as HubConnection }
  const view = renderHookWithProviders(() => useSignalRInvalidation(ref))
  view.queryClient.setQueryData(['agentTasks', 'summary', null, null, true], { byStatus: {} })
  act(() => callbacks.get('AgentTaskChanged')!({ taskId: 't1' }))
  expect(view.queryClient.getQueryState(['agentTasks', 'summary', null, null, true])?.isInvalidated).toBe(true)
  view.unmount()
})

it('CARD-2940: after a loss every evented list reads again on return; the first connect reads only the agent lists', async () => {
  const { useConnectionStore } = await import('../stores/connectionStore')
  const { EVENTED_AFTER_RETURN } = await import('./useSignalRInvalidation')
  const ref = { current: { on: vi.fn(), off: vi.fn() } as unknown as HubConnection }
  const keys = [['agents', 'list'], ['agents', 'detail', 'a1'], ['homeTasks', 'list'], ['agentTasks', 'list', false], ['agentTasks', 'summary'],
    ['agentTasks', 'pipeline'], ['attention', 'feed'], ['boards', 'b1']] as const
  const reads = new Map<string, number>()
  const view = renderHookWithProviders(() => {
    useSignalRInvalidation(ref)
    return keys.map((key) => useQuery({ queryKey: [...key], staleTime: Infinity,
      queryFn: async () => { const k = JSON.stringify(key); reads.set(k, (reads.get(k) ?? 0) + 1); return reads.get(k) } }))
  })
  const count = (key: readonly unknown[]) => reads.get(JSON.stringify(key)) ?? 0
  try {
    useConnectionStore.getState().setStatus('disconnected')
    await waitFor(() => expect(view.result.current.every((q) => q.isSuccess)).toBe(true))
    act(() => useConnectionStore.getState().setStatus('connected'))
    await waitFor(() => expect(count(['agents', 'list'])).toBe(2))
    expect(count(['homeTasks', 'list'])).toBe(1)

    act(() => useConnectionStore.getState().setStatus('reconnecting'))
    act(() => useConnectionStore.getState().setStatus('connected'))
    await waitFor(() => expect(count(['attention', 'feed'])).toBe(2))
    for (const key of keys.slice(0, 7)) expect(count(key), JSON.stringify(key)).toBeGreaterThanOrEqual(2)
    // A board has its own events and no poll here; it is not among the six.
    expect(count(['boards', 'b1'])).toBe(1)
    expect(EVENTED_AFTER_RETURN.map((k) => k.join('/'))).toEqual(['agents', 'homeTasks', 'agentTasks/list', 'agentTasks/summary', 'agentTasks/pipeline', 'attention'])
  } finally {
    view.unmount()
    useConnectionStore.getState().setStatus('disconnected')
  }
})

it('CARD-2940: a hidden tab only marks its lists old on events and reconnects, and reads each once when visible', async () => {
  const { useConnectionStore } = await import('../stores/connectionStore')
  const callbacks = new Map<string, (p: object) => void>()
  const ref = { current: { on: (name: string, fn: (p: object) => void) => callbacks.set(name, fn), off: vi.fn() } as unknown as HubConnection }
  const keys = [['agents', 'list'], ['agents', 'detail', 'a1'], ['homeTasks', 'list'], ['attention', 'feed'], ['boards', 'b1']] as const
  const reads = new Map<string, number>()
  const count = (key: readonly unknown[]) => reads.get(JSON.stringify(key)) ?? 0
  // Already connected at mount, so the first-connect read of the agent lists does not happen.
  useConnectionStore.getState().setStatus('connected')
  const view = renderHookWithProviders(() => {
    useSignalRInvalidation(ref)
    return keys.map((key) => useQuery({ queryKey: [...key], staleTime: Infinity,
      queryFn: async () => { const k = JSON.stringify(key); reads.set(k, (reads.get(k) ?? 0) + 1); return { id: 'a1', liveSession: { id: 's1' } } } }))
  })
  try {
    await waitFor(() => expect(view.result.current.every((q) => q.isSuccess)).toBe(true))
    act(() => focusManager.setFocused(false))
    act(() => {
      for (let i = 0; i < 3; i++) {
        callbacks.get('AgentTaskChanged')!({ taskId: 't1' })
        callbacks.get('SessionWorkingChanged')!({ sessionId: 's1' })
        callbacks.get('AgentChanged')!({ agentId: 'a1' })
      }
      useConnectionStore.getState().setStatus('reconnecting')
      useConnectionStore.getState().setStatus('connected')
    })
    await new Promise((resolve) => setTimeout(resolve, 20))
    for (const key of keys) expect(count(key), JSON.stringify(key)).toBe(1)
    for (const key of keys.slice(0, 4)) expect(view.queryClient.getQueryState([...key])?.isInvalidated, JSON.stringify(key)).toBe(true)

    act(() => focusManager.setFocused(true))
    await waitFor(() => expect(count(['attention', 'feed'])).toBe(2))
    await new Promise((resolve) => setTimeout(resolve, 20))
    for (const key of keys.slice(0, 4)) expect(count(key), JSON.stringify(key)).toBe(2)
    // No event named the board, so becoming visible does not read it.
    expect(count(['boards', 'b1'])).toBe(1)
  } finally {
    view.unmount()
    focusManager.setFocused(undefined)
    useConnectionStore.getState().setStatus('disconnected')
  }
})

it('CARD-2940: an event in a hidden tab during a running read still reads once when visible', async () => {
  const callbacks = new Map<string, (p: object) => void>()
  const ref = { current: { on: (name: string, fn: (p: object) => void) => callbacks.set(name, fn), off: vi.fn() } as unknown as HubConnection }
  const responses: Array<(value: number) => void> = []
  const view = renderHookWithProviders(() => {
    useSignalRInvalidation(ref)
    return useQuery({ queryKey: ['homeTasks', 'list'], staleTime: Infinity, queryFn: () => new Promise<number>((resolve) => responses.push(resolve)) })
  })
  try {
    await waitFor(() => expect(responses).toHaveLength(1))
    act(() => focusManager.setFocused(false))
    act(() => callbacks.get('AgentTaskChanged')!({ taskId: 't1' }))
    // The read that was already running ends with data from before the event, which clears isInvalidated.
    await act(async () => responses[0](1))
    await waitFor(() => expect(view.result.current.data).toBe(1))
    expect(responses).toHaveLength(1)

    act(() => focusManager.setFocused(true))
    await waitFor(() => expect(responses).toHaveLength(2))
    await act(async () => responses[1](2))
    await waitFor(() => expect(view.result.current.data).toBe(2))
    expect(responses).toHaveLength(2)
  } finally {
    view.unmount()
    focusManager.setFocused(undefined)
  }
})

it('CARD-2940: the open agent polls every 10 s, not 5 s', async () => {
  const { useAgent } = await import('../api/agents')
  server.use(http.get('/api/agents/a1', () => HttpResponse.json({ id: 'a1' })))
  const view = renderHookWithProviders(() => useAgent('a1'))
  await waitFor(() => expect(view.result.current.isSuccess).toBe(true))
  const options = view.queryClient.getQueryCache().find({ queryKey: ['agents', 'detail', 'a1'] })!.observers[0].options as { refetchInterval?: unknown }
  expect(options.refetchInterval).toBe(10_000)
  view.unmount()
})
