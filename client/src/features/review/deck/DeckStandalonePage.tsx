import { Alert, Anchor, Box, Button, Group, Skeleton, Stack, Text } from '@mantine/core'
import { TbArrowLeft, TbDownload } from 'react-icons/tb'
import { Link, useParams } from 'react-router'
import { ApiError, getApiErrorMessage } from '../../../api/client'
import { deckDownloadUrl, deckStandaloneUrl, useDeckList } from './deckApi'
import { DeckView } from './DeckView'

/**
 * GitHub #217 / #221: `/reviews/:runId/decks/:deckId`, the deck full screen (rendered by DeckShell, which keeps the slide in the hash) at a stable, shareable URL (`#/3` opens slide 3). It reads the
 * run's deck list, so the run's read scope applies: a viewer who cannot read the run gets the API's 403.
 */
export function DeckStandalonePage() {
  const { runId = '', deckId = '' } = useParams<{ runId: string; deckId: string }>()
  const list = useDeckList(runId)
  const deck = list.data?.decks.find((d) => d.id === deckId) ?? null
  const back = (
    <Anchor component={Link} to={`/reviews/${encodeURIComponent(runId)}?tab=deck&deck=${encodeURIComponent(deckId)}`} size="xs" c="dimmed">
      <Group gap={4}>
        <TbArrowLeft size={12} /> Review run
      </Group>
    </Anchor>
  )

  if (list.isLoading) return <Skeleton h="100vh" />
  if (list.error || !deck) {
    const forbidden = list.error instanceof ApiError && list.error.status === 403
    return (
      <Stack p="md" gap="sm">
        {back}
        <Alert color={forbidden ? 'orange' : 'gray'} title={forbidden ? 'You cannot read this review run' : 'No such deck'} data-testid="deck-page-missing">
          {list.error ? getApiErrorMessage(list.error, 'The deck could not be read.') : `This run has no deck ${deckId}.`}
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
