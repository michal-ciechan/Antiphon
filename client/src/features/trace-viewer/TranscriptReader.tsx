import { Box, Checkbox, Group, Paper, SegmentedControl, SimpleGrid, Stack, Text, TextInput, Tooltip } from '@mantine/core'
import { useElementSize } from '@mantine/hooks'
import { useMemo, useState, type ReactNode } from 'react'
import { TbSearch } from 'react-icons/tb'
import { ReaderAnswer, ReaderMoments, ReaderPrompt } from './ReaderTop'
import { ReaderStepDetails } from './ReaderStepDetails'
import { ReaderSteps } from './ReaderSteps'
import { keyMoments, type ReaderDoc } from './readerModel'
import { scrollToStep } from './readerWords'
import { useNow } from './useNow'
import classes from './reader.module.css'

export type ReaderView = 'steps' | 'tree'

/** Below this the details open under a step, and tokens per step move into them. */
const TWO_PANES = 760

export function ViewSwitch({ value, onChange }: { value: ReaderView; onChange: (next: ReaderView) => void }) {
  return (
    <SegmentedControl size="xs" value={value} onChange={(v) => onChange(v === 'tree' ? 'tree' : 'steps')} aria-label="Show as"
      data={[{ value: 'steps', label: 'Steps' }, { value: 'tree', label: 'Tree' }]} />
  )
}

/**
 * The transcript viewer: the result, then the moments that mattered, then every step with its raw input and output. `tree` is the
 * span tree with its numbers, one click away.
 */
export function TranscriptReader({ doc, clock = false, view, onView, selectedId, onSelect, onPick, tree, toolbar, downloads }: {
  doc: ReaderDoc
  clock?: boolean
  view: ReaderView
  onView: (next: ReaderView) => void
  selectedId: string | null
  onSelect: (id: string | null) => void
  /** A key moment was clicked: open its step, in Steps. */
  onPick: (id: string) => void
  tree: (narrow: boolean) => ReactNode
  toolbar?: ReactNode
  downloads: boolean
}) {
  const { ref, width } = useElementSize()
  const inline = width > 0 && width < TWO_PANES
  const [search, setSearch] = useState('')
  const [failuresOnly, setFailuresOnly] = useState(false)
  const [openThinking, setOpenThinking] = useState(false)
  const now = useNow(doc.state === 'running')
  const moments = useMemo(() => keyMoments(doc), [doc])
  const failures = doc.steps.filter((s) => s.failed || s.text.bad).length
  const heads = doc.groups.map((g) => g.head)
  const selected = [...doc.steps, ...heads].find((s) => s.id === selectedId)
  // Beside the list something is always open: the step that failed or answered, else the last one.
  const shown = selected ?? doc.steps.find((s) => s.text.icon === 'answer') ?? doc.steps.at(-1) ?? heads[0]
  const pick = (id: string) => {
    setSearch('')
    setFailuresOnly(false)
    onPick(id)
    scrollToStep(ref.current, id)
  }
  return (
    <Stack ref={ref} gap="sm" miw={0} data-testid="transcript-reader">
      <Paper withBorder p="xs">
        <Stack gap={6}>
          <SimpleGrid cols={inline ? 1 : 2} spacing="lg" verticalSpacing={6}>
            <ReaderAnswer doc={doc} downloads={downloads} />
            <ReaderMoments moments={moments} onPick={pick} />
          </SimpleGrid>
          <ReaderPrompt doc={doc} downloads={downloads} />
        </Stack>
      </Paper>
      <Group gap="sm" wrap="wrap" style={{ rowGap: 6 }}>
        <ViewSwitch value={view} onChange={onView} />
        {toolbar}
        {view === 'steps' && (
          <>
            <TextInput size="xs" placeholder="Search steps, input and output" aria-label="Search steps" leftSection={<TbSearch size={12} />}
              value={search}
              onChange={(e) => setSearch(e.currentTarget.value)} style={{ flex: '1 1 180px', maxWidth: 340 }} />
            {failures > 0 && <Checkbox size="xs" label={`Failures only (${failures})`} checked={failuresOnly}
              onChange={(e) => setFailuresOnly(e.currentTarget.checked)} />}
            {doc.steps.some((s) => s.thinking) && <Checkbox size="xs" label="Open thinking" checked={openThinking}
              onChange={(e) => setOpenThinking(e.currentTarget.checked)} />}
          </>
        )}
        {doc.gaps.length > 0 && (
          <Tooltip label={doc.gaps.join(' ')} multiline maw={320}><Text size="xs" c="yellow.4"
            tabIndex={0}>Some of it is cut short</Text></Tooltip>
        )}
      </Group>
      {view === 'tree' ? tree(inline) : (
        <Group align="flex-start" gap="md" wrap="nowrap" miw={0}>
          <Box style={{ flex: '3 1 0', minWidth: 0 }}>
            <ReaderSteps now={now} view={{ doc, clock, inline, downloads, selectedId: selected?.id ?? (inline ? null : shown?.id ?? null),
              onSelect, search, failuresOnly, openThinking }} />
          </Box>
          {!inline && shown && (
            <Paper withBorder p="sm" className={classes.detail} style={{ flex: '2 1 0', minWidth: 0 }} component="section"
              aria-label="Step">
              <ReaderStepDetails key={shown.id} doc={doc} step={shown} downloads={downloads} />
            </Paper>
          )}
        </Group>
      )}
    </Stack>
  )
}
