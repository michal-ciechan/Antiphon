import { Badge, HoverCard, Stack, Text } from '@mantine/core'
import { TbFileAlert } from 'react-icons/tb'
import type { DeckDiffFile } from './deckApi'
import { deckCoverage, deckCoverageLabel } from './deckCoverageSummary'

const STATE_TEXT: Record<DeckDiffFile['state'], string> = {
  full: 'in full',
  headers: 'hunk headers only',
  summarised: 'summarised',
  noText: 'no diff text',
}

function CoverageGroup({ title, files }: { title: string; files: DeckDiffFile[] }) {
  if (files.length === 0) return null
  return (
    <Stack gap={2}>
      <Text size="xs" fw={600}>{title} ({files.length})</Text>
      {files.map((f) => (
        <Text key={f.path} size="xs" ff="monospace" style={{ overflowWrap: 'anywhere' }}>
          {f.path}{f.state === 'full' ? '' : ` (${STATE_TEXT[f.state]})`}
        </Text>
      ))}
    </Stack>
  )
}

/**
 * GitHub #311: a slide written from part of the diff says so: a badge with how many files the model saw in full, and on hover which
 * files it saw in full, in part (hunk headers only, or summarised) or not at all. Nothing shows when it saw every file in full.
 */
export function DeckCoverageBadge({ files }: { files: readonly DeckDiffFile[] | null | undefined }) {
  const summary = deckCoverage(files)
  const label = deckCoverageLabel(summary)
  if (!summary || !label) return null
  return (
    <HoverCard width={420} shadow="md" withArrow openDelay={200} position="bottom-start">
      <HoverCard.Target>
        <Badge size="xs" variant="light" color="yellow" tt="none" leftSection={<TbFileAlert size={11} />} data-testid="deck-coverage">
          {label}
        </Badge>
      </HoverCard.Target>
      <HoverCard.Dropdown>
        <Stack gap="xs" data-testid="deck-coverage-files" mah={360} style={{ overflowY: 'auto' }}>
          <Text size="xs" c="dimmed">
            The model wrote this slide from part of the diff: production files come first, and files past the budget are sent as hunk
            headers or a summary (deck.diffChars).
          </Text>
          <CoverageGroup title="Seen in full" files={summary.full} />
          <CoverageGroup title="Seen in part" files={summary.part} />
          <CoverageGroup title="Not seen" files={summary.none} />
        </Stack>
      </HoverCard.Dropdown>
    </HoverCard>
  )
}
