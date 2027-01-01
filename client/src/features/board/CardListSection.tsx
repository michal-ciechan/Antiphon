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
  /** Loads the next page of the cards this state has not loaded (`state.hasOlder`), newest first. */
  onShowOlder?: (columnId: string) => void
  olderLoading?: boolean
  /** The last "Show older" page failed: the button asks for the same page again. */
  olderFailed?: boolean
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
  olderFailed = false,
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

  // With older cards not loaded, "no match" covers only the loaded ones: the scope line under the list says that instead.
  const body = state.cards.length === 0
    ? (filtered && state.hasOlder ? null : (
      <Text size="sm" c="dimmed" px="xs" py="sm" data-testid={`state-empty-${state.stateKey}`}>
        {emptyStateMessage(state, filtered)}
      </Text>
    ))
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

  // CARD-2931 review F4: a filter sees only the loaded cards, so say how many it looked at, and keep "Show older" while
  // cards are left, even when none of the loaded ones match. Review round 2: "left" is what the server says, not a count.
  const loadedCount = state.totalCount - state.unloadedCount
  const showOlder = state.hasOlder && (
    <Stack gap={2} align="center" py={6}>
      {filtered && (
        <Text size="xs" c="dimmed" data-testid={`filter-scope-${state.stateKey}`}>
          {state.cards.length === 0 ? 'No match' : `${state.cards.length} ${state.cards.length === 1 ? 'match' : 'matches'}`}
          {' in the '}{loadedCount.toLocaleString()} newest of {state.totalCount.toLocaleString()}
        </Text>
      )}
      {onShowOlder && (
        <Button
          size="compact-xs"
          variant="subtle"
          color={olderFailed ? 'red' : undefined}
          loading={olderLoading}
          onClick={() => onShowOlder(state.columnId)}
          data-testid={`show-older-${state.stateKey}`}
        >
          {olderFailed ? 'Could not load, try again' : 'Show older'}
          {state.unloadedCount > 0 && ` · ${state.unloadedCount.toLocaleString()} more`}
        </Button>
      )}
    </Stack>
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
