import { Alert, Anchor, Badge, Button, Group, Select, Skeleton, Stack, Text } from '@mantine/core'
import { TbDownload, TbExternalLink, TbPresentation } from 'react-icons/tb'
import { Link, useLocation, useSearchParams } from 'react-router'
import { getApiErrorMessage } from '../../../api/client'
import { DeckView } from './DeckView'
import { deckDownloadUrl, deckOptionLabel, deckStandaloneUrl, focusFromLocation, useDeckList, useGenerateDeck } from './deckApi'

/**
 * GitHub #217: the run page's Deck tab; GitHub #221: the deck renders with the client's React, Mantine, xyflow and highlight.js stack. It lists this run's PR explainer decks and every readable deck of the same PR, shows the chosen
 * one inline (the slide is in the URL, `#/3`), links to its standalone page and its single-file download, and generates a deck on demand (always available; the
 * default graph has no deck node, so no deck model call is made unless someone asks or a workflow adds the node).
 */
export function DeckTab({ runId }: { runId: string }) {
  const list = useDeckList(runId)
  const generate = useGenerateDeck(runId)
  const [params, setParams] = useSearchParams()
  const location = useLocation()
  const decks = list.data?.decks ?? []
  const chosen = decks.find((d) => d.id === params.get('deck')) ?? decks.find((d) => d.currentRun) ?? decks[0] ?? null

  const choose = (id: string | null) =>
    setParams(
      (p) => {
        if (id) p.set('deck', id)
        else p.delete('deck')
        return p
      },
      { replace: true },
    )

  if (list.isLoading) return <Skeleton h={360} radius="md" data-testid="deck-tab-loading" />
  if (list.error)
    return (
      <Alert color="red" title="Could not load the decks">
        {getApiErrorMessage(list.error, 'The deck list could not be read.')}
      </Alert>
    )

  return (
    <Stack gap="sm" data-testid="deck-tab">
      <Group justify="space-between" wrap="wrap" gap="xs">
        <Group gap="xs" wrap="wrap">
          {decks.length > 1 && (
            <Select
              size="xs"
              aria-label="Deck"
              w={420}
              value={chosen?.id ?? null}
              onChange={choose}
              data={decks.map((d) => ({ value: d.id, label: deckOptionLabel(d) }))}
              data-testid="deck-picker"
            />
          )}
          {chosen && (
            <>
              <Button
                size="compact-sm"
                variant="light"
                component={Link}
                to={deckStandaloneUrl(chosen)}
                target="_blank"
                leftSection={<TbExternalLink size={14} />}
                data-testid="deck-open-standalone"
              >
                Open standalone
              </Button>
              <Button
                size="compact-sm"
                variant="default"
                component="a"
                href={deckDownloadUrl(chosen)}
                download
                leftSection={<TbDownload size={14} />}
                data-testid="deck-download"
              >
                Download HTML
              </Button>
              <Badge variant="light" color="gray" tt="none">
                {chosen.slides} slides · {chosen.model ?? 'model'} · ${chosen.costUsd.toFixed(4)}
              </Badge>
            </>
          )}
        </Group>
        <Button
          size="compact-sm"
          leftSection={<TbPresentation size={14} />}
          loading={generate.isPending}
          onClick={() =>
            generate.mutate(focusFromLocation(location.hash, params), { onSuccess: (deck) => choose(deck.id) })
          }
          data-testid="deck-generate"
        >
          Generate deck
        </Button>
      </Group>
      {generate.error && (
        <Alert color="red" title="The deck was not generated">
          {getApiErrorMessage(generate.error, 'The deck model gave no usable answer.')}
        </Alert>
      )}
      {decks.length > 1 && (
        <Group gap={6} wrap="wrap" data-testid="deck-links">
          {decks.map((d) => (
            <Anchor key={d.id} component={Link} to={deckStandaloneUrl(d)} target="_blank" size="xs">
              {d.headSha.slice(0, 7)} {d.focusFile ?? ''}
            </Anchor>
          ))}
        </Group>
      )}
      {chosen ? (
        <DeckView runId={chosen.runId} deckId={chosen.id} minHeight={560} />
      ) : (
        <Text size="sm" c="dimmed" data-testid="deck-empty">
          No deck for this pull request yet.{' '}
          {list.data?.deckNode
            ? `The workflow's ${list.data.deckNode} node writes one after verify.`
            : 'The workflow has no deck node (it is off by default); generate one here.'}
        </Text>
      )}
    </Stack>
  )
}
