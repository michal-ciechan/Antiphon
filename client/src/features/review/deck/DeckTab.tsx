import { Alert, Anchor, Badge, Button, Group, Loader, Select, Skeleton, Stack, Text, Tooltip } from '@mantine/core'
import { useEffect, useRef } from 'react'
import { TbDownload, TbExternalLink, TbPresentation, TbRefresh } from 'react-icons/tb'
import { Link, useLocation, useSearchParams } from 'react-router'
import { getApiErrorMessage } from '../../../api/client'
import { DeckView } from './DeckView'
import {
  deckCostLabel,
  deckDownloadUrl,
  deckOptionLabel,
  deckStandaloneUrl,
  focusFromLocation,
  useDeckList,
  useGenerateDeck,
  useOpenDeck,
  useReviewPreferences,
  useSetReviewPreferences,
  type DeckList,
} from './deckApi'

/** GitHub #218: who set the deck setting, in words. */
function generationLine(list: DeckList): string | null {
  const g = list.generation
  if (!g) return null
  const by = g.source === 'user' ? 'your preference' : g.source === 'default' ? 'the default' : `the ${g.source} policy`
  return `Deck generation: ${g.mode} (${by})`
}

/**
 * GitHub #217: the run page's Deck tab; GitHub #221: the deck renders with the client's React, Mantine, xyflow and highlight.js stack. It lists this run's PR explainer decks and every readable deck of the same PR, shows the chosen
 * one inline (the slide is in the URL, `#/3`), links to its standalone page and its single-file download, and generates a deck on demand.
 * GitHub #218: the deck is lazy by default: opening this tab serves the deck cached for the run's head SHA and prompt version, or starts its
 * one generation call (a placeholder shows until it arrives). A deck of an older head stays readable, labelled stale with its SHA. With
 * `deck.generation: never` (a policy layer, or the viewer's own preference) the tab offers no generation and no download.
 */
export function DeckTab({ runId }: { runId: string }) {
  const list = useDeckList(runId)
  const generate = useGenerateDeck(runId)
  const open = useOpenDeck(runId)
  const prefs = useReviewPreferences()
  const setPrefs = useSetReviewPreferences()
  const [params, setParams] = useSearchParams()
  const location = useLocation()
  const decks = list.data?.decks ?? []
  const state = list.data?.state ?? 'none'
  const disabled = state === 'disabled'
  const chosen = decks.find((d) => d.id === params.get('deck')) ?? decks.find((d) => d.id === list.data?.currentDeckId) ?? decks.find((d) => d.currentRun) ?? decks[0] ?? null

  const choose = (id: string | null) =>
    setParams(
      (p) => {
        if (id) p.set('deck', id)
        else p.delete('deck')
        return p
      },
      { replace: true },
    )

  // GitHub #218: the first open of the tab generates the deck when none exists at the run's head and prompt version (lazy, one call).
  const started = useRef(false)
  useEffect(() => {
    if (started.current || !list.data || disabled || state === 'ready') return
    started.current = true
    open.mutate(undefined, { onSuccess: (result) => choose(result.deck.id) })
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [list.data, disabled, state])

  if (list.isLoading) return <Skeleton h={360} radius="md" data-testid="deck-tab-loading" />
  if (list.error)
    return (
      <Alert color="red" title="Could not load the decks">
        {getApiErrorMessage(list.error, 'The deck list could not be read.')}
      </Alert>
    )

  const preference = (
    <Select
      size="xs"
      w={200}
      aria-label="My deck preference"
      value={prefs.data?.deckGeneration ?? 'policy'}
      onChange={(v) => setPrefs.mutate(v === 'never' ? 'never' : v === 'lazy' ? 'lazy' : null)}
      data={[
        { value: 'policy', label: 'Decks: follow the policy' },
        { value: 'lazy', label: 'Decks: on open (lazy)' },
        { value: 'never', label: 'Decks: off for me' },
      ]}
      data-testid="deck-preference"
    />
  )

  if (disabled)
    return (
      <Stack gap="sm" data-testid="deck-tab">
        <Alert color="gray" title="PR explainer decks are off" data-testid="deck-disabled">
          {list.data?.generation?.source === 'user'
            ? 'You turned decks off for yourself. Choose another preference to see them again.'
            : `deck.generation is never (set by the ${list.data?.generation?.source ?? 'policy'} layer), so no deck is generated, opened or downloaded for this run.`}
        </Alert>
        <Group>{preference}</Group>
      </Stack>
    )

  const estimate = list.data?.estimatedCostUsd
  const incremental = list.data?.incremental ?? true
  const generating = open.isPending || generate.isPending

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
              <Badge variant="light" color="gray" tt="none" data-testid="deck-cost">
                {chosen.slides} slides · {deckCostLabel(chosen)}
              </Badge>
              {open.data?.deck.id === chosen.id && open.data.cached && (
                <Badge variant="light" color="teal" tt="none" data-testid="deck-cached">
                  from cache · no model call
                </Badge>
              )}
              {chosen.stale && (
                <Tooltip label={chosen.staleReason ?? 'Stale'}>
                  <Badge variant="light" color="orange" tt="none" data-testid="deck-stale">
                    stale · {chosen.headSha.slice(0, 7)}
                  </Badge>
                </Tooltip>
              )}
            </>
          )}
        </Group>
        <Group gap="xs">
          {preference}
          <Tooltip
            label={
              (estimate != null ? `About $${estimate.toFixed(4)} (this repo's recent decks).` : 'One model call.') +
              (incremental && decks.length > 0 ? ' Updates the newest deck of an earlier head: unchanged slides are carried over.' : '')
            }
          >
            <Button
              size="compact-sm"
              leftSection={<TbPresentation size={14} />}
              loading={generate.isPending && !generate.variables?.rebuild}
              disabled={open.isPending || generate.isPending}
              onClick={() => generate.mutate({ focus: focusFromLocation(location.hash, params) }, { onSuccess: (deck) => choose(deck.id) })}
              data-testid="deck-generate"
            >
              {state === 'ready' ? 'Generate again' : state === 'stale' && incremental ? 'Update deck' : 'Generate deck'}
            </Button>
          </Tooltip>
          {decks.length > 0 && (
            <Tooltip label="Ignores the previous deck: one model call writes every slide from the latest pack and the whole diff.">
              <Button
                size="compact-sm"
                variant="default"
                leftSection={<TbRefresh size={14} />}
                loading={generate.isPending && !!generate.variables?.rebuild}
                disabled={open.isPending || generate.isPending}
                onClick={() =>
                  generate.mutate({ focus: focusFromLocation(location.hash, params), rebuild: true }, { onSuccess: (deck) => choose(deck.id) })
                }
                data-testid="deck-rebuild"
              >
                Rebuild from scratch
              </Button>
            </Tooltip>
          )}
        </Group>
      </Group>
      {list.data && (
        <Text size="xs" c="dimmed" data-testid="deck-state">
          {generationLine(list.data)} · {state === 'ready' ? 'deck ready' : state === 'stale' ? 'stale: the head or the deck prompt changed' : 'never generated'}
          {chosen ? ` · total so far $${(chosen.totalCostUsd ?? chosen.costUsd).toFixed(4)}` : ''}
        </Text>
      )}
      {(open.error || generate.error) && (
        <Alert color="red" title="The deck was not generated">
          {getApiErrorMessage(open.error ?? generate.error, 'The deck model gave no usable answer.')}
        </Alert>
      )}
      {decks.length > 1 && (
        <Group gap={6} wrap="wrap" data-testid="deck-links">
          {decks.map((d) => (
            <Anchor key={d.id} component={Link} to={deckStandaloneUrl(d)} target="_blank" size="xs">
              {d.headSha.slice(0, 7)} {d.focusFile ?? ''}
              {d.stale ? ' (stale)' : ''}
            </Anchor>
          ))}
        </Group>
      )}
      {generating && (
        <Stack gap={6} data-testid="deck-generating">
          <Group gap="xs">
            <Loader size="xs" />
            <Text size="sm" c="dimmed">
              {incremental && decks.length > 0 && !generate.variables?.rebuild
                ? 'Updating the deck from the previous head: the interdiff and the previous deck go to the model; unchanged slides are carried over.'
                : `Generating the deck: one model call${estimate != null ? `, about $${estimate.toFixed(4)}` : ''}. Every slide arrives together.`}
            </Text>
          </Group>
          <Skeleton h={320} radius="md" />
        </Stack>
      )}
      {!generating &&
        (chosen ? (
          <DeckView runId={chosen.runId} deckId={chosen.id} minHeight={560} />
        ) : (
          <Text size="sm" c="dimmed" data-testid="deck-empty">
            No deck for this pull request yet.{' '}
            {list.data?.deckNode ? `The workflow's ${list.data.deckNode} node writes one after verify.` : 'Opening this tab generates one.'}
          </Text>
        ))}
    </Stack>
  )
}
