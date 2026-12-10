import { Alert, Anchor, Badge, Button, Group, Paper, SegmentedControl, Skeleton, Stack, Text, Tooltip } from '@mantine/core'
import { useEffect, useMemo, useRef, useState } from 'react'
import { TbRefresh } from 'react-icons/tb'
import { Link } from 'react-router'
import { getApiErrorMessage } from '../../../api/client'
import {
  deckPromptLine,
  deckStandaloneUrl,
  slideChange,
  slideChangeBadge,
  slidesToOpen,
  storyAtVersions,
  useDeck,
  useDeckList,
  useOpenSlide,
  useRegenerateSlide,
  type DeckDetail,
} from './deckApi'
import { DeckShell } from './DeckShell'

/** The slides the model writes (code writes "Read first" and "Test plan" from the diff alone, so they cannot be regenerated). */
const MODEL_SLIDES = new Set(['The change', 'Call path', 'Questions', 'Rollout', 'Summary card', 'Configuration', 'Rollback', 'Watch after release'])

/** GitHub #219: a deck over several pull requests is updated whole, not slide by slide. */
const MULTI_KINDS = new Set(['linked', 'release-range'])

/**
 * GitHub #221: one stored deck (story and hunks JSON) rendered with the client's React stack. GitHub #218: each model-written slide has
 * "Regenerate slide" (one call with the deck as context; the other slides stay) and, once regenerated, a picker between its versions
 * with each version's model, tokens and cost.
 */
export function DeckView({ runId, deckId, minHeight, canRegenerate = true }: { runId: string; deckId: string; minHeight?: number | string; canRegenerate?: boolean }) {
  const deck = useDeck(runId, deckId)
  if (deck.isLoading) return <Skeleton h={minHeight ?? 480} radius="md" />
  if (deck.error || !deck.data)
    return (
      <Alert color="red" title="Could not load the deck">
        {getApiErrorMessage(deck.error, 'The deck could not be read.')}
      </Alert>
    )
  return <VersionedDeck runId={runId} deckId={deckId} detail={deck.data} minHeight={minHeight} canRegenerate={canRegenerate} />
}

function VersionedDeck({ runId, deckId, detail, minHeight, canRegenerate }: { runId: string; deckId: string; detail: DeckDetail; minHeight?: number | string; canRegenerate: boolean }) {
  const regenerate = useRegenerateSlide(runId, deckId)
  const openSlide = useOpenSlide(runId, deckId)
  const prefetchNext = useDeckList(runId).data?.prefetchNext === true
  const [picked, setPicked] = useState<Record<number, number>>({})
  // GitHub #218 (reopened): the slide on screen; a pending one (outline-first deck) is written when shown, the next too with prefetch.
  const [currentIndex, setCurrentIndex] = useState(0)
  const requested = useRef(new Set<number>())
  const pending = useMemo(() => new Set(detail.story.pending ?? []), [detail.story.pending])
  useEffect(() => {
    for (const slide of slidesToOpen(detail.story, currentIndex, prefetchNext)) {
      if (requested.current.has(slide)) continue
      requested.current.add(slide)
      openSlide.mutate(slide, { onError: () => requested.current.delete(slide) })
    }
    // openSlide is a fresh object each render; the deck, the slide shown and the setting decide what to open.
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [detail.story, currentIndex, prefetchNext])
  const shown = useMemo<DeckDetail>(() => ({ ...detail, story: storyAtVersions(detail, picked) }), [detail, picked])
  const versions = detail.slideVersions ?? []

  const toolbar = (index: number) => {
    const slide = detail.story.slides[index]
    const own = versions.filter((v) => v.slide === index).sort((a, b) => a.version - b.version)
    const latest = own.length > 0 ? own[own.length - 1].version : undefined
    const current = picked[index] ?? latest
    const at = own.find((v) => v.version === current)
    const change = slideChange(detail, index)
    const changeBadge = slideChangeBadge(change)
    return (
      <Group gap="xs" data-testid="deck-slide-toolbar">
        <CurrentSlide index={index} onIndex={setCurrentIndex} />
        {pending.has(index) && (
          <Badge variant="light" color="yellow" tt="none" data-testid="deck-slide-writing">
            {openSlide.isError && !openSlide.isPending ? 'Not written: the deck model gave no usable slide' : 'Writing this slide…'}
          </Badge>
        )}
        {own.length > 1 && (
          <SegmentedControl
            size="xs"
            aria-label="Slide version"
            value={String(current)}
            onChange={(v) => setPicked((p) => ({ ...p, [index]: Number(v) }))}
            data={own.map((v) => ({ value: String(v.version), label: `v${v.version}` }))}
            data-testid="deck-slide-versions"
          />
        )}
        {changeBadge && (
          <Tooltip label={change?.note ?? ''} disabled={!change?.note}>
            <Badge variant="light" color={changeBadge.color} tt="none" data-testid="deck-slide-change">
              {changeBadge.label}
              {change?.status === 'unchanged' && change.carriedFrom ? ` · carried from ${change.carriedFrom.slice(0, 7)}` : ''}
            </Badge>
          </Tooltip>
        )}
        {at && at.source === 'regenerate' && (
          <Badge variant="light" color="grape" tt="none" data-testid="deck-slide-cost">
            {at.model ?? 'model'} · {(at.inputTokens + at.outputTokens).toLocaleString()} tokens · ${at.costUsd.toFixed(4)}
          </Badge>
        )}
        {canRegenerate && slide && MODEL_SLIDES.has(slide.kicker) && !MULTI_KINDS.has(detail.deck.kind) && !pending.has(index) && (
          <Tooltip label="One model call with the deck as context; the other slides stay as they are.">
            <Button
              size="compact-xs"
              variant="light"
              leftSection={<TbRefresh size={12} />}
              loading={regenerate.isPending && regenerate.variables === index + 1}
              onClick={() =>
                regenerate.mutate(index + 1, {
                  onSuccess: (result) => setPicked((p) => ({ ...p, [index]: result.version.version })),
                })
              }
              data-testid="deck-regenerate-slide"
            >
              Regenerate slide
            </Button>
          </Tooltip>
        )}
      </Group>
    )
  }

  return (
    <>
      {regenerate.error && (
        <Alert color="red" title="The slide was not regenerated" mb="xs">
          <Text size="sm">{getApiErrorMessage(regenerate.error, 'The deck model gave no usable slide.')}</Text>
        </Alert>
      )}
      {detail.update && <DeckChanges runId={runId} detail={detail} />}
      {deckPromptLine(detail.story) && (
        <Text size="xs" c="dimmed" mb="xs" data-testid="deck-prompt-layers">
          {deckPromptLine(detail.story)}
        </Text>
      )}
      <DeckShell detail={shown} minHeight={minHeight} slideToolbar={toolbar} />
    </>
  )
}

/** GitHub #218 (reopened): reports the slide on screen (the toolbar is drawn for the current slide only). */
function CurrentSlide({ index, onIndex }: { index: number; onIndex: (index: number) => void }) {
  useEffect(() => onIndex(index), [index, onIndex])
  return null
}

/**
 * GitHub #218 follow-up: the "Changes since <old sha>" panel of an updated deck: each slide's change (unchanged and carried over, updated
 * with why, new, removed), the interdiff it was built from, how the inputs were split and each call's cost, and a link to the previous
 * deck, which stays readable. A rebuilt deck says it ignored the previous one.
 */
export function DeckChanges({ runId, detail }: { runId: string; detail: DeckDetail }) {
  const list = useDeckList(runId)
  const update = detail.update
  if (!update) return null
  if (update.mode === 'rebuild')
    return (
      <Text size="xs" c="dimmed" mb="xs" data-testid="deck-changes">
        Rebuilt from scratch: the previous deck was not sent.
      </Text>
    )
  const since = update.previousHeadSha?.slice(0, 7) ?? 'the previous head'
  const previous = list.data?.decks.find((d) => d.id === update.previousDeckId)
  const count = (status: string) => update.changes.filter((c) => c.status === status).length
  return (
    <Paper withBorder p="xs" mb="xs" radius="md" data-testid="deck-changes">
      <Group justify="space-between" gap="xs" wrap="wrap">
        <Text size="sm" fw={600}>
          Changes since {since}
        </Text>
        <Group gap={6}>
          <Badge size="sm" variant="light" color="gray" tt="none">
            {count('unchanged')} unchanged
          </Badge>
          <Badge size="sm" variant="light" color="blue" tt="none">
            {count('updated')} updated
          </Badge>
          <Badge size="sm" variant="light" color="teal" tt="none">
            {count('added')} new
          </Badge>
          {count('removed') > 0 && (
            <Badge size="sm" variant="light" color="red" tt="none">
              {count('removed')} removed
            </Badge>
          )}
          {previous && (
            <Anchor component={Link} to={deckStandaloneUrl(previous)} target="_blank" size="xs" data-testid="deck-previous-link">
              previous deck ({since})
            </Anchor>
          )}
        </Group>
      </Group>
      <Stack gap={2} mt={4}>
        {update.changes.map((c) => (
          <Text key={`${c.id}-${c.slide}`} size="xs" data-testid="deck-change-row">
            <b>{c.slide >= 0 ? `${c.slide + 1}. ` : ''}{c.kicker}</b> · {c.status === 'added' ? 'new' : c.status}
            {c.note ? `: ${c.note}` : ''}
          </Text>
        ))}
        <Text size="xs" c="dimmed">
          {update.interdiff === 'full-diff' ? `Whole diff (${update.interdiffNote ?? 'the previous head was not reachable'})` : `Interdiff: ${update.interdiffFiles.length} file(s)`}
          {' · '}
          {update.split === 'single' ? 'one call' : update.split === 'named-inputs' ? 'one call, inputs split by slide and file' : `${update.calls.length} calls (split by slide group, then merged)`}
          {` · ${update.inputChars.toLocaleString()} of ${update.budgetChars.toLocaleString()} chars budget`}
        </Text>
      </Stack>
    </Paper>
  )
}
