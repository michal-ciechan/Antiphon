import { ActionIcon, Badge, Box, Drawer, Group, Kbd, Modal, SimpleGrid, Stack, Table, Text, Title } from '@mantine/core'
import { PrRef } from '../../../shared/PrRef'
import { useCallback, useEffect, useMemo, useState, type ReactNode } from 'react'
import { TbChevronLeft, TbChevronRight, TbHelp } from 'react-icons/tb'
import { useLocation, useNavigate } from 'react-router'
import {
  BlockCard,
  ChangeSummary,
  DiffHunk,
  FileList,
  InfoCard,
  PrTable,
  QuestionCard,
  RefLink,
  RolloutPlan,
  TestMatrix,
  type DeckContext,
} from './DeckBlocks'
import { DeckCoverageBadge } from './DeckCoverage'
import { deckImageUrl, deckSlideIndex, type DeckBlock, type DeckDetail, type DeckDiffFile, type DeckFlowNode, type DeckSlide } from './deckApi'
import { FlowDiagram } from './FlowDiagram'
import { slideForKey } from './deckNav'
import { deckFileKey } from './deckLinks'

const KEYS: [string, string][] = [
  ['→ PgDn Space', 'Next slide'],
  ['← PgUp', 'Previous slide'],
  ['Home / End', 'First / last slide'],
  ['1 to 9', 'Go to that slide'],
  ['B', 'Flip flows between Before and After'],
  ['Enter on a flow node', "Open the node's hunks"],
  ['Esc', 'Close the drawer or this help'],
  ['?', 'This help'],
]

function isTyping(target: EventTarget | null): boolean {
  const el = target as HTMLElement | null
  if (!el) return false
  const tag = el.tagName
  return tag === 'INPUT' || tag === 'TEXTAREA' || tag === 'SELECT' || el.isContentEditable
}

const isStory = (slide: DeckSlide) => slide.kicker === 'Before and after'

function Block({ block, ctx, after, combined, setAfter, open }: {
  block: DeckBlock
  ctx: DeckContext
  after: boolean
  combined: boolean
  setAfter: (v: boolean) => void
  open: (n: DeckFlowNode) => void
}) {
  switch (block.type) {
    case 'summary':
      return (
        <BlockCard testId="block-summary">
          <ChangeSummary block={block} />
        </BlockCard>
      )
    case 'files':
      return (
        <BlockCard testId="block-files">
          <FileList paths={block.paths} ctx={ctx} />
        </BlockCard>
      )
    case 'flow':
      return (
        <BlockCard testId="block-flow">
          <FlowDiagram block={block} after={after} combined={combined} onAfterChange={setAfter} onOpen={open} />
        </BlockCard>
      )
    case 'hunk':
      return (
        <Box mb="sm">
          <DiffHunk hunk={ctx.hunks.get(block.hunk)} ctx={ctx} note={block.note} from={block.from} />
        </Box>
      )
    case 'question':
      return (
        <BlockCard testId="block-question">
          <QuestionCard block={block} ctx={ctx} />
        </BlockCard>
      )
    case 'tests':
      return (
        <BlockCard testId="block-tests">
          <TestMatrix rows={block.rows} ctx={ctx} />
        </BlockCard>
      )
    case 'plan':
      return (
        <BlockCard testId="block-plan">
          <RolloutPlan steps={block.steps} />
        </BlockCard>
      )
    case 'card':
      return (
        <BlockCard testId="block-card">
          <InfoCard title={block.title} body={block.body} />
        </BlockCard>
      )
    case 'prs':
      return (
        <BlockCard testId="block-prs">
          <PrTable title={block.title} rows={block.rows} moved={ctx.moved} />
        </BlockCard>
      )
    case 'image':
      // GitHub #315: a screenshot from the PR body, served by the deck's image route (never loaded from the body's address).
      return (
        <BlockCard testId="block-image">
          <figure style={{ margin: 0 }}>
            {ctx.imageUrl ? (
              <img src={ctx.imageUrl(block.id)} alt={block.alt || block.caption} loading="lazy" style={{ maxWidth: '100%', borderRadius: 4 }} />
            ) : null}
            <Text component="figcaption" size="xs" c="dimmed" mt={4}>
              {block.pair ? (
                <Badge size="xs" variant="light" color={block.pair === 'before' ? 'gray' : 'teal'} mr={6}>
                  {block.pair}
                </Badge>
              ) : null}
              {block.caption}
            </Text>
          </figure>
        </BlockCard>
      )
  }
}

/**
 * GitHub #221: one slide: kicker, title and its columns of blocks in the slide's layout. GitHub #311: `coverage` (the slide's own
 * deck.diff selection, else the deck's) shows a badge when the slide was written from part of the diff.
 */
export function DeckSlideView({ slide, ctx, after, setAfter, open, coverage }: { slide: DeckSlide; ctx: DeckContext; after: boolean; setAfter: (v: boolean) => void; open: (n: DeckFlowNode) => void; coverage?: readonly DeckDiffFile[] | null }) {
  const cols = slide.layout === 'single' ? 1 : 2
  return (
    <Stack gap="xs" data-testid="deck-slide">
      <Group gap="xs" wrap="wrap">
        <Text size="xs" tt="uppercase" c="blue" fw={600} style={{ letterSpacing: '0.08em' }}>
          {slide.kicker}
        </Text>
        <DeckCoverageBadge files={slide.diffCoverage ?? coverage} />
      </Group>
      <Title order={2}>{slide.title}</Title>
      <SimpleGrid cols={{ base: 1, md: cols }} spacing="md">
        {slide.columns.map((column, i) => (
          <div key={i} style={{ minWidth: 0 }}>
            {column.map((block, j) => (
              <Block key={j} block={block} ctx={ctx} after={after} combined={isStory(slide)} setAfter={setAfter} open={open} />
            ))}
          </div>
        ))}
      </SimpleGrid>
    </Stack>
  )
}

/**
 * GitHub #221: the deck shell, rendered with the client's stack (Mantine blocks, `@xyflow/react` flows, highlight.js hunks) in the
 * Deck tab and on the standalone page. The URL keeps the slide (`#/3`); keys: arrows, PgUp/PgDn, Space, Home/End, 1 to 9, `?`
 * for help, B for Before/After, Esc to close the drawer. A flow node (click or Enter) opens the drawer with its hunks.
 */
export function DeckShell({
  detail,
  minHeight,
  slideToolbar,
}: {
  detail: DeckDetail
  minHeight?: number | string
  /** GitHub #218: per-slide actions (regenerate, version picker) for the slide at this 0-based index. */
  slideToolbar?: (index: number) => ReactNode
}) {
  const { story, hunks } = detail
  const count = story.slides.length
  const location = useLocation()
  const navigate = useNavigate()
  const current = deckSlideIndex(location.hash, count)
  const slide = story.slides[Math.max(0, current)]
  const [after, setAfter] = useState(true)
  const [help, setHelp] = useState(false)
  const [drawer, setDrawer] = useState<DeckFlowNode | null>(null)

  const members = detail.deck.members
  const ctx = useMemo<DeckContext>(
    () => ({
      pr: story.pr,
      // GitHub #219: in a deck over several pull requests a file is keyed by its repo too, so the same path in two repos stays apart.
      files: new Map(hunks.files.flatMap((f) => (f.repo ? [[deckFileKey(f.path, f.repo), f] as const] : [[f.path, f] as const]))),
      hunks: new Map(hunks.hunks.map((h) => [h.id, h])),
      prs: story.prs,
      moved: new Set((members ?? []).filter((m) => m.moved).map((m) => `${m.repo}#${m.prNumber}`.toLowerCase())),
      imageUrl: (id: string) => deckImageUrl(detail.deck, id),
    }),
    [story.pr, story.prs, hunks, members, detail.deck],
  )

  const go = useCallback(
    (index: number) => {
      setDrawer(null)
      navigate({ pathname: location.pathname, search: location.search, hash: `#/${index + 1}` }, { replace: true })
    },
    [navigate, location.pathname, location.search],
  )

  useEffect(() => {
    const onKey = (event: KeyboardEvent) => {
      if (isTyping(event.target) || event.ctrlKey || event.metaKey || event.altKey) return
      if (event.key === 'Escape') {
        setDrawer(null)
        setHelp(false)
        return
      }
      if (event.key === '?') {
        setHelp((open) => !open)
        return
      }
      if (event.key === 'b' || event.key === 'B') {
        if (slide && !isStory(slide)) setAfter((a) => !a)
        return
      }
      if (drawer) return
      const next = slideForKey(event.key, current, count)
      if (next !== null) {
        event.preventDefault()
        go(next)
      }
    }
    window.addEventListener('keydown', onKey)
    return () => window.removeEventListener('keydown', onKey)
  }, [current, count, go, drawer, slide])

  const open = useCallback((node: DeckFlowNode) => setDrawer(node), [])

  return (
    <Stack gap="sm" mih={minHeight} data-testid="deck-shell" data-slide={current + 1}>
      <Group justify="space-between" wrap="wrap" gap="xs">
        <Group gap={6} wrap="wrap">
          <Text size="sm" fw={600}>
            <PrRef repo={story.pr.repo} number={story.pr.number} url={story.pr.url} full size="sm" dimmed={false} />: {story.pr.title}
          </Text>
          {story.pr.chips.map((chip, i) => (
            <Badge key={i} size="xs" variant="light" color={{ ok: 'teal', info: 'blue', warn: 'yellow', risk: 'red' }[chip.tone]} tt="none">
              {chip.label}
            </Badge>
          ))}
        </Group>
        <Group gap={4}>
          <ActionIcon variant="default" aria-label="Previous slide" onClick={() => go(Math.max(0, current - 1))} disabled={current === 0}>
            <TbChevronLeft size={16} />
          </ActionIcon>
          <Text size="xs" c="dimmed" data-testid="deck-position">
            {current + 1} / {count}
          </Text>
          <ActionIcon variant="default" aria-label="Next slide" onClick={() => go(Math.min(count - 1, current + 1))} disabled={current >= count - 1}>
            <TbChevronRight size={16} />
          </ActionIcon>
          <ActionIcon variant="subtle" aria-label="Keyboard help" onClick={() => setHelp(true)}>
            <TbHelp size={16} />
          </ActionIcon>
        </Group>
      </Group>
      {slideToolbar && slide && <Group justify="flex-end">{slideToolbar(Math.max(0, current))}</Group>}
      {slide && <DeckSlideView slide={slide} ctx={ctx} after={after} setAfter={setAfter} open={open} coverage={story.diffCoverage} />}
      <Group gap={4} justify="center">
        {story.slides.map((s, i) => (
          <ActionIcon key={i} size="xs" radius="xl" variant={i === current ? 'filled' : 'light'} aria-label={`Slide ${i + 1}: ${s.title}`} onClick={() => go(i)}>
            <Text size="9px">{i + 1}</Text>
          </ActionIcon>
        ))}
      </Group>
      <Drawer opened={drawer !== null} onClose={() => setDrawer(null)} position="right" size="xl" title={drawer?.label} data-testid="deck-drawer">
        {drawer && (
          <Stack gap="sm" data-testid="deck-drawer-body">
            <Group gap={6}>
              <Badge variant="light" tt="none">
                {drawer.state}
              </Badge>
              {drawer.symbol && <Text size="xs" ff="monospace">{drawer.symbol}</Text>}
              {drawer.ref && <RefLink refTo={drawer.ref} ctx={ctx} />}
            </Group>
            {drawer.hunks.length === 0 && (
              <Text size="sm" c="dimmed">
                No hunk for this node.
              </Text>
            )}
            {drawer.hunks.map((id) => (
              <DiffHunk key={id} hunk={ctx.hunks.get(id)} ctx={ctx} />
            ))}
          </Stack>
        )}
      </Drawer>
      <Modal opened={help} onClose={() => setHelp(false)} title="Deck keys" data-testid="deck-help">
        <Table fz="sm">
          <Table.Tbody>
            {KEYS.map(([keys, what]) => (
              <Table.Tr key={keys}>
                <Table.Td>
                  <Kbd>{keys}</Kbd>
                </Table.Td>
                <Table.Td>{what}</Table.Td>
              </Table.Tr>
            ))}
          </Table.Tbody>
        </Table>
      </Modal>
      {detail.problems.length > 0 && (
        <Text size="xs" c="dimmed" data-testid="deck-problems">
          The engine dropped or downgraded {detail.problems.length} model reference(s): {detail.problems.slice(0, 3).join(' ')}
        </Text>
      )}
    </Stack>
  )
}
