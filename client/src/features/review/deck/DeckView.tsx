import { Alert, Badge, Button, Group, SegmentedControl, Skeleton, Text, Tooltip } from '@mantine/core'
import { useMemo, useState } from 'react'
import { TbRefresh } from 'react-icons/tb'
import { getApiErrorMessage } from '../../../api/client'
import { storyAtVersions, useDeck, useRegenerateSlide, type DeckDetail } from './deckApi'
import { DeckShell } from './DeckShell'

/** The slides the model writes (code writes "Read first" and "Test plan" from the diff alone, so they cannot be regenerated). */
const MODEL_SLIDES = new Set(['The change', 'Call path', 'Questions', 'Rollout'])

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
  const [picked, setPicked] = useState<Record<number, number>>({})
  const shown = useMemo<DeckDetail>(() => ({ ...detail, story: storyAtVersions(detail, picked) }), [detail, picked])
  const versions = detail.slideVersions ?? []

  const toolbar = (index: number) => {
    const slide = detail.story.slides[index]
    const own = versions.filter((v) => v.slide === index).sort((a, b) => a.version - b.version)
    const latest = own.length > 0 ? own[own.length - 1].version : undefined
    const current = picked[index] ?? latest
    const at = own.find((v) => v.version === current)
    return (
      <Group gap="xs" data-testid="deck-slide-toolbar">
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
        {at && at.source === 'regenerate' && (
          <Badge variant="light" color="grape" tt="none" data-testid="deck-slide-cost">
            {at.model ?? 'model'} · {(at.inputTokens + at.outputTokens).toLocaleString()} tokens · ${at.costUsd.toFixed(4)}
          </Badge>
        )}
        {canRegenerate && slide && MODEL_SLIDES.has(slide.kicker) && (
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
      <DeckShell detail={shown} minHeight={minHeight} slideToolbar={toolbar} />
    </>
  )
}
