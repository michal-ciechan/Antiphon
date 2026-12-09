import { Alert, Skeleton } from '@mantine/core'
import { getApiErrorMessage } from '../../../api/client'
import { useDeck } from './deckApi'
import { DeckShell } from './DeckShell'

/** GitHub #221: one stored deck (story and hunks JSON) rendered with the client's React stack. */
export function DeckView({ runId, deckId, minHeight }: { runId: string; deckId: string; minHeight?: number | string }) {
  const deck = useDeck(runId, deckId)
  if (deck.isLoading) return <Skeleton h={minHeight ?? 480} radius="md" />
  if (deck.error || !deck.data)
    return (
      <Alert color="red" title="Could not load the deck">
        {getApiErrorMessage(deck.error, 'The deck could not be read.')}
      </Alert>
    )
  return <DeckShell detail={deck.data} minHeight={minHeight} />
}
