import { Badge, Box, CloseButton, Group, Loader, Paper, Text, TextInput, UnstyledButton } from '@mantine/core'
import { useDebouncedValue } from '@mantine/hooks'
import {
  useEffect,
  useMemo,
  useRef,
  useState,
  type CSSProperties,
  type KeyboardEvent as ReactKeyboardEvent,
} from 'react'
import { TbSearch } from 'react-icons/tb'
import { useBoards, useCardSearch, type CardDto } from '../../api/boards'
import { displayIdentifier, externalIssueTag } from '../../shared/cardIdentifier'
import { isTypingTarget, uniqueExactHit } from './cardSearch'

/** How long typing must pause before the box asks the server. */
export const SEARCH_DEBOUNCE_MS = 250

/**
 * The board's search box. Typing filters the board locally (the parent owns `query`) AND, after a
 * short pause, asks `GET /api/cards/search` across every board, listing hits under the box: cards
 * the board view cannot show (other boards, archived when the Archived chip is on, collapsed
 * columns). Enter opens the highlighted hit, or directly the one card a `183` / `#183` / `GH-183` /
 * `CARD-0183` / issue-URL query names exactly. `/` anywhere outside a text field focuses the box.
 */
export function BoardSearchBox({
  query,
  onQueryChange,
  includeArchived,
  localCards,
  onOpenHit,
  width,
  style,
}: {
  query: string
  onQueryChange: (value: string) => void
  includeArchived: boolean
  /** Cards already on the board view: an exact reference among them opens on Enter without waiting. */
  localCards: readonly CardDto[]
  onOpenHit: (card: CardDto) => void
  width?: number
  style?: CSSProperties
}) {
  const inputRef = useRef<HTMLInputElement>(null)
  const [open, setOpen] = useState(false)
  const [active, setActive] = useState(0)
  const term = query.trim()
  const [debounced] = useDebouncedValue(term, SEARCH_DEBOUNCE_MS)
  const search = useCardSearch(debounced, { includeArchived })
  const { data: boards } = useBoards()
  const settled = debounced === term
  const results = useMemo(
    () => (settled && search.data ? search.data.cards : []),
    [settled, search.data],
  )
  const boardNames = useMemo(
    () => new Map((boards ?? []).map((board) => [board.id, `${board.projectName} / ${board.name}`])),
    [boards],
  )

  useEffect(() => {
    const onKey = (event: KeyboardEvent) => {
      if (event.key !== '/' || event.ctrlKey || event.metaKey || event.altKey || event.defaultPrevented) return
      if (isTypingTarget(event.target)) return
      event.preventDefault()
      inputRef.current?.focus()
      inputRef.current?.select()
    }
    window.addEventListener('keydown', onKey)
    return () => window.removeEventListener('keydown', onKey)
  }, [])

  const openHit = (card: CardDto) => {
    setOpen(false)
    inputRef.current?.blur()
    onOpenHit(card)
  }

  const onKeyDown = (event: ReactKeyboardEvent<HTMLInputElement>) => {
    if (event.key === 'Escape') {
      setOpen(false)
      return
    }
    if (event.key === 'ArrowDown' || event.key === 'ArrowUp') {
      if (results.length === 0) return
      event.preventDefault()
      setOpen(true)
      const step = event.key === 'ArrowDown' ? 1 : -1
      setActive((current) => (current + step + results.length) % results.length)
      return
    }
    if (event.key !== 'Enter' || !term) return
    event.preventDefault()
    const exact = uniqueExactHit([...results, ...localCards], term)
    const pick = exact ?? results[active] ?? results[0]
    if (pick) openHit(pick)
  }

  const showList = open && term.length > 0
  const loading = !settled || search.isFetching

  return (
    <Box pos="relative" w={width} style={style}>
      <TextInput
        ref={inputRef}
        placeholder="Search cards…  ( / )"
        aria-label="Search cards"
        leftSection={<TbSearch size={14} />}
        value={query}
        onFocus={() => setOpen(true)}
        onBlur={() => setOpen(false)}
        onKeyDown={onKeyDown}
        onChange={(event) => {
          onQueryChange(event.currentTarget.value)
          setActive(0)
          setOpen(true)
        }}
        rightSection={query
          ? <CloseButton size="sm" aria-label="Clear search" onClick={() => onQueryChange('')} />
          : null}
      />
      {showList && (
        <Paper
          withBorder
          shadow="md"
          role="listbox"
          aria-label="Card search results"
          style={{
            position: 'absolute', top: '100%', left: 0, marginTop: 4, zIndex: 300,
            minWidth: '100%', width: 440, maxWidth: 'calc(100vw - 32px)', maxHeight: 380, overflowY: 'auto',
          }}
        >
          {loading && results.length === 0 && (
            <Group gap="xs" p="xs">
              <Loader size="xs" />
              <Text size="xs" c="dimmed">Searching all boards…</Text>
            </Group>
          )}
          {search.isError && settled && (
            <Text size="xs" c="red" p="xs">Search failed</Text>
          )}
          {!loading && !search.isError && results.length === 0 && (
            <Text size="xs" c="dimmed" p="xs">No cards match on any board</Text>
          )}
          {results.map((card, index) => (
            <UnstyledButton
              key={card.id}
              role="option"
              aria-selected={index === active}
              display="block"
              w="100%"
              px="xs"
              py={6}
              style={{ background: index === active ? 'var(--mantine-color-default-hover)' : undefined }}
              onMouseDown={(event) => event.preventDefault()}
              onMouseEnter={() => setActive(index)}
              onClick={() => openHit(card)}
            >
              <Group gap={6} wrap="nowrap">
                <Text size="xs" fw={600} ff="monospace">{displayIdentifier(card.identifier)}</Text>
                {card.externalIssue && (
                  <Badge size="xs" variant="light" color="gray">{externalIssueTag(card.externalIssue)}</Badge>
                )}
                <Text size="sm" truncate style={{ flex: 1, minWidth: 0 }}>{card.title}</Text>
              </Group>
              <Text size="xs" c="dimmed" truncate>
                {boardNames.get(card.boardId) ?? 'Unknown board'} · {card.status}
                {card.archivedAt ? ' · archived' : ''}
              </Text>
            </UnstyledButton>
          ))}
          {search.data && settled && search.data.total > results.length && (
            <Text size="xs" c="dimmed" p="xs">{search.data.total - results.length} more — refine the search</Text>
          )}
        </Paper>
      )}
    </Box>
  )
}
