import { Alert, Skeleton } from '@mantine/core'
import { getApiErrorMessage } from '../../../api/client'
import { useDeckHtml } from './deckApi'

/**
 * GitHub #217: the deck's single-file HTML (the same file the download gives) in a sandboxed frame, opened at `slide` (1-based).
 * Scripts run in an opaque origin; links open in a new tab.
 */
export function DeckFrame({ runId, deckId, height, slide }: { runId: string; deckId: string; height: number | string; slide?: number }) {
  const html = useDeckHtml(runId, deckId)
  if (html.isLoading) return <Skeleton h={height} radius="md" />
  if (html.error || html.data === undefined)
    return (
      <Alert color="red" title="Could not load the deck">
        {getApiErrorMessage(html.error, 'The deck could not be read.')}
      </Alert>
    )
  const doc = slide ? html.data.replace('<html lang="en">', `<html lang="en" data-start="${slide}">`) : html.data
  return (
    <iframe
      title="PR explainer deck"
      srcDoc={doc}
      sandbox="allow-scripts allow-popups allow-popups-to-escape-sandbox"
      style={{ width: '100%', height, border: 0, borderRadius: 8 }}
      data-testid="deck-frame"
    />
  )
}
