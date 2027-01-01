import { useQueries, useQueryClient } from '@tanstack/react-query'
import { useMemo, useState } from 'react'
import { boardKeys, fetchColumnCards, type BoardColumnCardsDto, type BoardDetailDto, type CardDto } from '../../api/boards'

interface PageRequest {
  columnId: string
  before: string
}

/**
 * The board page's "Show older". The summary view sends a terminal column's newest cards, its real count and the cursor
 * after its last sent card; each click loads the page of cards older than the last card the column holds and merges it
 * in, so the filters, the search and the counts see those cards too.
 *
 * CARD-2931 review: pages go by cursor, not offset, so a card finishing or reopening meanwhile never shifts a page: nothing
 * is skipped and nothing comes twice. Page i+1 is asked only once page i has loaded, from page i's own `next`, so a failed
 * (or offline) page is asked again by the next click instead of being stepped over. The pages sit under the board's query
 * key, so a board event refetches them; a card that moved to another column meanwhile is shown only where the summary has it.
 */
export function useOlderColumnCards(board: BoardDetailDto, includeArchived: boolean) {
  const queryClient = useQueryClient()
  const [requested, setRequested] = useState<{ key: string; pages: Record<string, number> }>({ key: '', pages: {} })
  const key = `${board.id}:${includeArchived}`
  const pages = requested.key === key ? requested.pages : {}

  const requests: PageRequest[] = []
  for (const column of board.columns) {
    let before = column.olderBefore ?? null
    for (let index = 0; index < (pages[column.id] ?? 0) && before; index++) {
      requests.push({ columnId: column.id, before })
      const page = queryClient.getQueryData<BoardColumnCardsDto>(
        boardKeys.columnCards(board.id, column.id, includeArchived, before))
      if (!page) break
      before = page.next
    }
  }

  const results = useQueries({
    queries: requests.map((request) => ({
      queryKey: boardKeys.columnCards(board.id, request.columnId, includeArchived, request.before),
      queryFn: () => fetchColumnCards(board.id, request.columnId, request.before, includeArchived),
    })),
  })

  const loaded = results.map((result) => result.data?.cards ?? [])
  const loadedKey = results.map((result) => result.dataUpdatedAt).join(',')
  const merged = useMemo<BoardDetailDto>(() => {
    if (requests.length === 0) return board
    const older = new Map<string, CardDto[]>()
    requests.forEach((request, index) => {
      older.set(request.columnId, [...(older.get(request.columnId) ?? []), ...(loaded[index] ?? [])])
    })
    // Each card once, and where the summary has it: a card that reopened since its page loaded is in another column now.
    const seen = new Set(board.columns.flatMap((column) => column.cards.map((card) => card.id)))
    return {
      ...board,
      columns: board.columns.map((column) => {
        const extra = older.get(column.id)
        if (!extra?.length) return column
        return { ...column, cards: [...column.cards, ...extra.filter((card) => !seen.has(card.id) && !!seen.add(card.id))] }
      }),
    }
    // `loadedKey` stands for `loaded`, a fresh array every render.
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [board, loadedKey, requests.length])

  const lastOf = (columnId: string) => {
    let last = -1
    requests.forEach((request, index) => { if (request.columnId === columnId) last = index })
    return last
  }
  const columnIds = [...new Set(requests.map((request) => request.columnId))]
  const loadingColumns = new Set(columnIds.filter((columnId) => results[lastOf(columnId)]?.isFetching))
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
      // Still loading (or waiting for the network), or the column is complete: nothing to add.
      if (!last?.data || last.data.next === null) return
    }
    const chain = requests.filter((request) => request.columnId === columnId).length
    setRequested({ key, pages: { ...pages, [columnId]: chain + 1 } })
  }

  return { board: merged, showOlder, loadingColumns, failedColumns }
}
