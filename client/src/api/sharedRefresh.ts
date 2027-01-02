import type { QueryClient } from '@tanstack/react-query'

/**
 * CARD-2933 review: one refresh of a cached query, shared by hub events and local actions (stop, edit, a refused message).
 * A read already running is never cancelled: it publishes its result, and everything asked meanwhile shares one follow-up read
 * per cache entry. Kept per query client, so the hub's handlers and the pages' actions share the same follow-ups.
 */
const pendingByClient = new WeakMap<QueryClient, Set<string>>()

export function refreshShared(queryClient: QueryClient, key: readonly unknown[]): Promise<void> {
  let pending = pendingByClient.get(queryClient)
  if (!pending) {
    pending = new Set<string>()
    pendingByClient.set(queryClient, pending)
  }
  const waits: Promise<unknown>[] = []
  for (const query of queryClient.getQueryCache().findAll({ queryKey: key })) {
    if (pending.has(query.queryHash)) continue
    const filters = { queryKey: query.queryKey, exact: true }
    const running = query.state.fetchStatus === 'fetching'
    const refresh = () => queryClient.invalidateQueries(filters, { cancelRefetch: false })
    const current = refresh()
    if (running) {
      const waiting = pending
      waiting.add(query.queryHash)
      waits.push(current.then(() => {
        waiting.delete(query.queryHash)
        return refresh()
      }))
    } else {
      waits.push(current)
    }
  }
  return Promise.all(waits).then(() => undefined)
}
