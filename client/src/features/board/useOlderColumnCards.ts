import { useQueries, useQueryClient } from '@tanstack/react-query'
import { useEffect, useMemo, useRef, useState } from 'react'
import { boardKeys, fetchColumnCards, type BoardColumnCardsDto, type BoardDetailDto, type CardDto } from '../../api/boards'

interface PageRequest {
  columnId: string
  /** The summary's version of the column; the page must answer under the same one. */
  version: string
  before: string
}

/**
 * The board page's "Show older". The summary view sends a terminal column's newest cards, its real count, the cursor after
 * its last sent card and the column's version; each click loads the page of cards older than the last card the column
 * holds and merges it in, so the filters, the search and the counts see those cards too.
 *
 * CARD-2931 review: pages go by cursor, not offset, so a card finishing or reopening meanwhile never shifts a page: nothing
 * is skipped and nothing comes twice. Page i+1 is asked only once page i has loaded, from page i's own `next`, so a failed
 * (or offline) page is asked again by the next click instead of being stepped over.
 *
 * Review round 2: a page belongs to the summary it was asked under. Pages are keyed by the summary's column version, so a
 * page still on its way when the column changed lands under the old version and the new summary's chain asks again; a page
 * whose own version differs from the summary's was read against another column (the summary is the stale one then: the
 * page was asked after it arrived), so it is not merged and the summary is read again. Whether older cards are left is the
 * server's `next` (or the summary's cursor), never a count.
 */
/** CARD-2931 review round 3: a column that keeps changing re-reads the summary at most this often. */
export const SUMMARY_REREAD_MIN_MS = 2_000

export function useOlderColumnCards(board: BoardDetailDto, includeArchived: boolean) {
  const queryClient = useQueryClient()
  const [requested, setRequested] = useState<{ key: string; pages: Record<string, number> }>({ key: '', pages: {} })
  const key = `${board.id}:${includeArchived}`
  const pages = requested.key === key ? requested.pages : {}

  const requests: PageRequest[] = []
  for (const column of board.columns) {
    const version = column.olderVersion ?? ''
    let before = column.olderBefore ?? null
    for (let index = 0; index < (pages[column.id] ?? 0) && before; index++) {
      requests.push({ columnId: column.id, version, before })
      const page = queryClient.getQueryData<BoardColumnCardsDto>(
        boardKeys.columnCards(board.id, column.id, includeArchived, version, before))
      if (!page || page.version !== version) break
      before = page.next
    }
  }

  const results = useQueries({
    queries: requests.map((request) => ({
      queryKey: boardKeys.columnCards(board.id, request.columnId, includeArchived, request.version, request.before),
      queryFn: () => fetchColumnCards(board.id, request.columnId, request.before, includeArchived),
    })),
  })
  const usable = (index: number) => {
    const data = results[index]?.data
    return data && data.version === requests[index]?.version ? data : null
  }

  // A page answered under another version: read the summary again (once per answer), its new version re-keys the chain.
  const stale = requests
    .map((request, index) => {
      const data = results[index]?.data
      return data && data.version !== request.version ? `${request.columnId}:${request.version}:${data.version}` : null
    })
    .filter((item): item is string => item !== null)
  const staleKey = stale.join(',')
  const refreshed = useRef(new Set<string>())
  const lastReread = useRef(0)
  const pendingReread = useRef<ReturnType<typeof setTimeout> | null>(null)
  useEffect(() => () => { if (pendingReread.current) clearTimeout(pendingReread.current) }, [])
  useEffect(() => {
    const fresh = stale.filter((item) => !refreshed.current.has(item))
    if (fresh.length === 0) return
    fresh.forEach((item) => refreshed.current.add(item))
    // Round 3: cards changing all the time would re-read without end; one re-read per SUMMARY_REREAD_MIN_MS at most, the
    // stale answers meanwhile sharing the one already waiting.
    if (pendingReread.current) return
    const reread = () => {
      pendingReread.current = null
      lastReread.current = Date.now()
      void queryClient.invalidateQueries({
        queryKey: includeArchived ? boardKeys.detailArchived(board.id) : boardKeys.detailSummary(board.id),
        exact: true,
      })
    }
    const wait = lastReread.current + SUMMARY_REREAD_MIN_MS - Date.now()
    if (wait <= 0) reread()
    else pendingReread.current = setTimeout(reread, wait)
    // `staleKey` stands for `stale`, a fresh array every render.
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [staleKey, queryClient, board.id, includeArchived])

  const lastOf = (columnId: string) => {
    let last = -1
    requests.forEach((request, index) => { if (request.columnId === columnId) last = index })
    return last
  }

  const loadedKey = results.map((result) => `${result.dataUpdatedAt}:${result.data?.version ?? ''}`).join(',')
  const requestsKey = requests.map((request) => `${request.columnId}:${request.version}:${request.before}`).join(',')
  const merged = useMemo<BoardDetailDto>(() => {
    if (requests.length === 0) return board
    const older = new Map<string, CardDto[]>()
    requests.forEach((request, index) => {
      older.set(request.columnId, [...(older.get(request.columnId) ?? []), ...(usable(index)?.cards ?? [])])
    })
    // Each card once, and where the summary has it: a card that reopened since its page loaded is in another column now.
    const seen = new Set(board.columns.flatMap((column) => column.cards.map((card) => card.id)))
    return {
      ...board,
      columns: board.columns.map((column) => {
        const last = lastOf(column.id)
        if (last < 0) return column
        const extra = older.get(column.id) ?? []
        // Older cards are left while the last page says so, or while it is still on its way, failed or being re-asked.
        const page = usable(last)
        const olderBefore = page ? (page.next ?? undefined) : requests[last]!.before
        return {
          ...column,
          olderBefore,
          cards: [...column.cards, ...extra.filter((card) => !seen.has(card.id) && !!seen.add(card.id))],
        }
      }),
    }
    // `loadedKey` and `requestsKey` stand for `results` and `requests`, fresh arrays every render.
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [board, loadedKey, requestsKey])

  const columnIds = [...new Set(requests.map((request) => request.columnId))]
  const loadingColumns = new Set(columnIds.filter((columnId) => {
    const index = lastOf(columnId)
    const last = results[index]
    return !!last?.isFetching || (!!last?.data && !usable(index))
  }))
  const failedColumns = new Set(columnIds.filter((columnId) => {
    const last = results[lastOf(columnId)]
    return !!last?.isError && !last.isFetching
  }))

  const showOlder = (columnId: string) => {
    const index = lastOf(columnId)
    if (index >= 0) {
      const last = results[index]
      if (last?.isError) {
        void last.refetch()
        return
      }
      // Still loading (or waiting for the network or a fresh summary), or the server says the column is complete.
      const page = usable(index)
      if (!page || page.next === null) return
    } else if (!board.columns.find((column) => column.id === columnId)?.olderBefore) {
      return
    }
    const chain = requests.filter((request) => request.columnId === columnId).length
    setRequested({ key, pages: { ...pages, [columnId]: chain + 1 } })
  }

  return { board: merged, showOlder, loadingColumns, failedColumns }
}
