import { useMutation, useQueryClient } from '@tanstack/react-query'
import { boardKeys, type MoveCardRequest, type MoveCardResult } from '../../api/boards'
import { apiPatch } from '../../api/client'

/**
 * Suggestion `lost-text`: a move that leaves the card where it is until the server has answered. `useMoveCard` puts the card in its
 * new column at once, which takes the row, its window and the typed reason off the screen before anyone knows if the move worked.
 */
export function useMoveCardInPlace(boardId: string) {
  const queryClient = useQueryClient()
  return useMutation({
    mutationFn: ({ cardId, request }: { cardId: string; request: MoveCardRequest }) =>
      apiPatch<MoveCardResult>(`/cards/${cardId}`, request),
    onSettled: (_result, _error, { cardId }) => refreshCard(queryClient, boardId, cardId),
  })
}

/** After a refusal too: it is often an out-of-date card, and a second try needs the current one. */
export function refreshCard(queryClient: ReturnType<typeof useQueryClient>, boardId: string, cardId: string) {
  for (const queryKey of [
    boardKeys.detail(boardId), boardKeys.all, boardKeys.allDetails, boardKeys.cards, boardKeys.card(cardId),
    boardKeys.cardRevisions(cardId),
  ])
    void queryClient.invalidateQueries({ queryKey })
}

interface FailedMove {
  columnId: string
  reason: string
  message: string
  at: number
}

const failedMoves = new Map<string, FailedMove>()
const KEEP_MS = 10_000

/** When the refresh shows the card in another column its row is drawn anew; this hands the text over to that new row. */
export const keepFailedMove = (cardId: string, move: Omit<FailedMove, 'at'>) => failedMoves.set(cardId, { ...move, at: Date.now() })
export const forgetFailedMove = (cardId: string) => failedMoves.delete(cardId)
export function failedMove(cardId: string): FailedMove | undefined {
  const move = failedMoves.get(cardId)
  return move && Date.now() - move.at < KEEP_MS ? move : undefined
}
