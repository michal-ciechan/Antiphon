import { Alert, Anchor, Box, Button, Group, Loader, Skeleton, Stack, Text } from '@mantine/core'
import { useEffect, useRef } from 'react'
import { TbArrowLeft, TbDownload } from 'react-icons/tb'
import { Link, useNavigate, useParams, useSearchParams } from 'react-router'
import { ApiError, getApiErrorMessage } from '../../../api/client'
import { deckDownloadUrl, deckInputsPending, deckStandaloneUrl, useDeckList, useOpenDeck } from './deckApi'
import { DeckView } from './DeckView'

/**
 * GitHub #217 / #221: `/reviews/:runId/decks/:deckId`, the deck full screen (rendered by DeckShell, which keeps the slide in the hash) at a stable, shareable URL (`#/3` opens slide 3). It reads the
 * run's deck list, so the run's read scope applies: a viewer who cannot read the run gets the API's 403.
 * GitHub #218: `/reviews/:runId/decks/current` opens the deck at the run's head lazily (the cached deck, or one outline) and
 * then moves to that deck's own URL. Each slide is written when it is opened. With `perSlide` false, one model call writes every slide.
 * With `deck.generation: never` it offers no generation and no download.
 * GitHub #317: `/decks/current?kind=finding&finding=F3` opens (or writes) the deck for that finding of the run.
 */
export function DeckStandalonePage() {
  const { runId = '', deckId = '' } = useParams<{ runId: string; deckId: string }>()
  const list = useDeckList(runId)
  const open = useOpenDeck(runId)
  const navigate = useNavigate()
  // GitHub #219: `/decks/current?kind=summary` opens that kind's deck lazily (the PR comment's summary card link).
  const [search] = useSearchParams()
  const kind = search.get('kind') ?? undefined
  const finding = search.get('finding') ?? undefined
  const wantsCurrent = deckId === 'current'
  const disabled = list.data?.state === 'disabled'
  const started = useRef<string | null>(null)
  const openCurrent = () => open.mutate(finding ? { kind, finding } : kind, {
    onSuccess: (result) => navigate({ pathname: result.deck.standalonePath, hash: window.location.hash }, { replace: true }),
  })

  useEffect(() => {
    const key = `${runId}/${kind ?? 'reviewer'}/${finding ?? ''}`
    if (!wantsCurrent || !list.data || disabled || started.current === key) return
    started.current = key
    openCurrent()
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [wantsCurrent, list.data, disabled, runId, kind, finding])

  const deck = list.data?.decks.find((d) => d.id === deckId) ?? null
  const back = (
    <Anchor component={Link} to={`/reviews/${encodeURIComponent(runId)}?tab=deck${wantsCurrent ? '' : `&deck=${encodeURIComponent(deckId)}`}`} size="xs" c="dimmed">
      <Group gap={4}>
        <TbArrowLeft size={12} /> Review run
      </Group>
    </Anchor>
  )

  if (list.isLoading) return <Skeleton h="100vh" />
  if (wantsCurrent && !disabled && !list.error && !open.error)
    return (
      <Stack p="md" gap="sm" data-testid="deck-page-generating">
        {back}
        <Group gap="xs">
          <Loader size="xs" />
          <Text size="sm" c="dimmed">
            {list.data?.perSlide === false
              ? 'Opening the deck: the cached deck at this head, or one model call that writes every slide.'
              : 'Opening the deck: the cached deck at this head, or one outline. Each slide is written when it is opened.'}
          </Text>
        </Group>
        <Skeleton h="70vh" radius="md" />
      </Stack>
    )
  if (list.error || open.error || disabled || !deck) {
    const error = list.error ?? open.error
    const forbidden = error instanceof ApiError && error.status === 403
    const pending = wantsCurrent && !disabled && deckInputsPending(error)
    return (
      <Stack p="md" gap="sm">
        {back}
        <Alert
          color={forbidden ? 'orange' : 'gray'}
          title={forbidden ? 'You cannot read this review run' : disabled ? 'PR explainer decks are off' : pending ? 'Waiting for review results' : 'No such deck'}
          data-testid="deck-page-missing"
        >
          {error
            ? getApiErrorMessage(error, 'The deck could not be read.')
            : disabled
              ? `deck.generation is never (set by ${list.data?.generation?.source ?? 'the policy'}).`
              : `This run has no deck ${deckId}.`}
          {pending && <Button size="compact-sm" ml="xs" onClick={openCurrent}>Retry opening deck</Button>}
        </Alert>
      </Stack>
    )
  }

  return (
    <Stack gap={4} p={6} h="100vh" data-testid="deck-page">
      <Group justify="space-between" gap="xs">
        {back}
        <Text size="xs" c="dimmed">
          {deck.title}
          {deck.stale ? ` · stale (${deck.headSha.slice(0, 7)})` : ''}
        </Text>
        <Group gap="xs">
          {list.data!.decks.length > 1 &&
            list.data!.decks
              .filter((d) => d.id !== deck.id)
              .map((d) => (
                <Anchor key={d.id} component={Link} to={deckStandaloneUrl(d)} size="xs">
                  {d.headSha.slice(0, 7)} {d.focusFile ?? ''}
                </Anchor>
              ))}
          <Button size="compact-xs" variant="default" component="a" href={deckDownloadUrl(deck)} download leftSection={<TbDownload size={12} />}>
            Download HTML
          </Button>
        </Group>
      </Group>
      <Box style={{ flex: 1, overflow: 'auto' }} px="sm">
        <DeckView runId={deck.runId} deckId={deck.id} minHeight="calc(100vh - 60px)" />
      </Box>
    </Stack>
  )
}
