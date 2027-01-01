import { Badge, Box, Button, Group, Stack, Text, UnstyledButton } from '@mantine/core'
import { TbChevronDown, TbChevronRight } from 'react-icons/tb'
import type { BoardColumnDto } from '../../api/boards'
import { BAND_THRESHOLD, emptyStateMessage, quadrantBands, quadrantLabel, type StateShape } from './boardShapeModel'
import { stateColor } from './boardVisuals'
import { SortableCardList } from './SortableCardList'

interface CardListSectionProps {
  state: StateShape
  boardId: string
  columns: BoardColumnDto[]
  now: Date
  filtered: boolean
  /** False when this state is the selected one and owns the whole list. */
  collapsible: boolean
  expanded: boolean
  onToggle: (stateKey: string) => void
  onOpenCard: (cardId: string) => void
  expandedBands: ReadonlySet<string>
  onToggleBand: (bandKey: string) => void
  layout?: 'row' | 'stacked'
  /** Loads the next page of the cards this state has not loaded (`state.unloadedCount`), newest first. */
  onShowOlder?: (columnId: string) => void
  olderLoading?: boolean
}

export function CardListSection({
  state,
  boardId,
  columns,
  now,
  filtered,
  collapsible,
  expanded,
  onToggle,
  onOpenCard,
  expandedBands,
  onToggleBand,
  layout = 'row',
  onShowOlder,
  olderLoading = false,
}: CardListSectionProps) {
  const banded = state.cards.length > BAND_THRESHOLD
  const bands = banded ? quadrantBands(state.cards) : []
  const reorderable = !state.isTerminal && !filtered

  const list = (cards: typeof state.cards) => (
    <SortableCardList
      cards={cards}
      boardId={boardId}
      columns={columns}
      now={now}
      onOpen={onOpenCard}
      layout={layout}
      enabled={reorderable}
    />
  )

  const body = state.cards.length === 0
    ? (
      <Text size="sm" c="dimmed" px="xs" py="sm" data-testid={`state-empty-${state.stateKey}`}>
        {emptyStateMessage(state, filtered)}
      </Text>
    )
    : banded
      ? (
        <Stack gap={2}>
          {bands.map((band, index) => {
            const bandKey = `${state.stateKey}:${band.quadrant}`
            // The first two bands are open; the rest collapse to a summary row, because 31 cards
            // is otherwise a page of scrolling before the important ones are even counted.
            const open = index < 2 || expandedBands.has(bandKey)
            return (
              <Box key={band.quadrant}>
                <UnstyledButton
                  onClick={() => onToggleBand(bandKey)}
                  aria-expanded={open}
                  aria-label={`${quadrantLabel(band.quadrant)} band, ${band.cards.length} cards`}
                  w="100%"
                >
                  <Group gap={8} align="center" mt={index === 0 ? 0 : 8} mb={2} wrap="nowrap">
                    {open ? <TbChevronDown size={13} /> : <TbChevronRight size={13} />}
                    <Text size="xs" fw={700} c="dimmed" style={{ letterSpacing: '0.05em' }}>
                      {quadrantLabel(band.quadrant)} — {band.cards.length}
                    </Text>
                    <Box style={{ flex: 1, borderTop: '1px solid var(--mantine-color-dark-5)' }} />
                  </Group>
                </UnstyledButton>
                {open && list(band.cards)}
              </Box>
            )
          })}
        </Stack>
      )
      : list(state.cards)

  const showOlder = onShowOlder && state.unloadedCount > 0 && (
    <Group justify="center" py={6}>
      <Button
        size="compact-xs"
        variant="subtle"
        loading={olderLoading}
        onClick={() => onShowOlder(state.columnId)}
        data-testid={`show-older-${state.stateKey}`}
      >
        Show older · {state.unloadedCount} more
      </Button>
    </Group>
  )

  return (
    <Box data-testid={`board-column-${state.stateKey}`} mb={collapsible ? 4 : 0}>
      {collapsible
        ? (
          <UnstyledButton
            onClick={() => onToggle(state.stateKey)}
            aria-expanded={expanded}
            aria-label={`${state.name} group, ${state.filteredCount} cards`}
            w="100%"
          >
            <Group gap={8} align="center" mt="xs" mb={2} wrap="nowrap">
              {expanded ? <TbChevronDown size={14} /> : <TbChevronRight size={14} />}
              <Text size="xs" fw={700} tt="uppercase" c={stateColor(state.cardStatus)}>
                {state.name}
              </Text>
              <Badge size="xs" variant="outline" color="gray">
                {filtered ? `${state.filteredCount} of ${state.totalCount}` : state.filteredCount}
              </Badge>
              <Box style={{ flex: 1, borderTop: '1px solid var(--mantine-color-dark-5)' }} />
            </Group>
          </UnstyledButton>
        )
        : null}
      {(!collapsible || expanded) && body}
      {(!collapsible || expanded) && showOlder}
    </Box>
  )
}
