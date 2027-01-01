import { useQueries } from '@tanstack/react-query'
import { useMemo, useState } from 'react'
import { boardKeys, fetchColumnCards, type BoardDetailDto, type CardDto } from '../../api/boards'

export const OLDER_PAGE_SIZE = 200

/**
 * The board page's "Show older". The summary view sends a terminal column's newest cards and its real count; each click
 * loads the next page after what the column already holds and merges it in, so the filters, the search and the counts
 * see those cards too. The pages sit under the board's query key, so a board invalidation refetches them.
 */
export function useOlderColumnCards(board: BoardDetailDto, includeArchived: boolean) {
  const [requested, setRequested] = useState<{ key: string; pages: Record<string, number> }>({ key: '', pages: {} })
  const key = `${board.id}:${includeArchived}`
  const pages = requested.key === key ? requested.pages : {}

  const requests = board.columns.flatMap((column) =>
    Array.from({ length: pages[column.id] ?? 0 }, (_, index) => ({
      columnId: column.id,
      skip: column.cards.length + index * OLDER_PAGE_SIZE,
    })))

  const results = useQueries({
    queries: requests.map((request) => ({
      queryKey: boardKeys.columnCards(board.id, request.columnId, includeArchived, request.skip),
      queryFn: () => fetchColumnCards(board.id, request.columnId, request.skip, OLDER_PAGE_SIZE, includeArchived),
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
    return {
      ...board,
      columns: board.columns.map((column) => {
        const extra = older.get(column.id)
        if (!extra?.length) return column
        // A card finished between the summary and a page load shifts the pages by one: keep each card once.
        const seen = new Set(column.cards.map((card) => card.id))
        return { ...column, cards: [...column.cards, ...extra.filter((card) => !seen.has(card.id) && !!seen.add(card.id))] }
      }),
    }
    // `loadedKey` stands for `loaded`, a fresh array every render.
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [board, loadedKey, requests.length])

  const loadingColumns = new Set(requests.filter((_, index) => results[index]?.isFetching).map((request) => request.columnId))

  const showOlder = (columnId: string) => {
    setRequested({ key, pages: { ...pages, [columnId]: (pages[columnId] ?? 0) + 1 } })
  }

  return { board: merged, showOlder, loadingColumns }
}
