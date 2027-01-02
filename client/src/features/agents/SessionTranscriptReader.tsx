import { Badge, Box, Button, Checkbox, Group, Loader, Paper, ScrollArea, Stack, Text, TextInput, Tooltip } from '@mantine/core'
import { useElementSize } from '@mantine/hooks'
import { useMemo, useState, type RefObject } from 'react'
import { TbArrowDown, TbSearch } from 'react-icons/tb'
import type { TranscriptEntryDto } from '../../api/sessions'
import { ReaderStepDetails } from '../trace-viewer/ReaderStepDetails'
import { ReaderSteps, type OlderSteps } from '../trace-viewer/ReaderSteps'
import { ReaderAnswer, ReaderMoments, ReaderPrompt } from '../trace-viewer/ReaderTop'
import { TranscriptDownload } from '../trace-viewer/TranscriptDownload'
import { ViewSwitch, type ReaderView } from '../trace-viewer/TranscriptReader'
import { keyMoments } from '../trace-viewer/readerModel'
import { STATE, scrollToStep, tokensText, tokensTitle } from '../trace-viewer/readerWords'
import { useNow } from '../trace-viewer/useNow'
import { SessionTranscriptTrace } from './SessionTranscriptTrace'
import { readerFromEntries } from './sessionReader'

const TWO_PANES = 1000

/**
 * The transcript viewer for a live agent, a task or a stored session: the newest answer and what mattered stay in view, and the steps
 * below follow the newest one. The panel that owns the live stream passes the lines and the scroll area.
 */
export function SessionTranscriptReader({ sessionId, entries, fitHeight, viewportRef, onScroll, tree, older }: {
  sessionId: string
  entries: TranscriptEntryDto[]
  fitHeight: boolean
  viewportRef: RefObject<HTMLDivElement | null>
  onScroll: () => void
  /** Offer the tree, which the server makes from the stored lines. */
  tree: boolean
  /** The page has the newest lines only and can ask for those before them. */
  older?: OlderSteps
}) {
  const { ref, width } = useElementSize()
  const inline = width < TWO_PANES
  const [view, setView] = useState<ReaderView>('steps')
  const [selectedId, setSelectedId] = useState<string | null>(null)
  const [searching, setSearching] = useState(false)
  const [search, setSearch] = useState('')
  const [failuresOnly, setFailuresOnly] = useState(false)
  const [atEnd, setAtEnd] = useState(true)
  const partial = older?.more ?? false
  const doc = useMemo(() => readerFromEntries(entries, `session-${sessionId.slice(0, 8)}`, partial), [entries, sessionId, partial])
  const moments = useMemo(() => keyMoments(doc), [doc])
  const now = useNow(doc.state === 'running')
  const failures = doc.steps.filter((s) => s.failed || s.text.bad).length
  const selected = [...doc.steps, ...doc.groups.map((g) => g.head)].find((s) => s.id === selectedId)
  const state = STATE[doc.state]
  const pick = (id: string) => {
    setView('steps')
    setSearch('')
    setFailuresOnly(false)
    setSelectedId(id)
    scrollToStep(ref.current, id)
  }
  return (
    <Stack ref={ref} gap={6} miw={0} data-testid="session-reader"
      style={fitHeight ? { minHeight: 0, flexGrow: 1 } : { minHeight: 0 }}>
      <Group justify="space-between" gap={6} wrap="wrap" style={{ rowGap: 4 }}>
        <Group gap={8} wrap="nowrap" miw={partial ? 0 : undefined}>
          <Badge size="sm" variant="light" color={state.color} style={partial ? { flexShrink: 0 } : undefined}
            leftSection={doc.state === 'running' ? <Loader size={9} color="yellow" type="dots" /> : undefined}>{state.label}</Badge>
          <Text size="xs" c="dimmed" truncate={partial} style={{ whiteSpace: 'nowrap' }}
            title={doc.totals.tokens ? tokensTitle(doc.totals.tokens) : undefined}>
            {partial ? 'Newest ' : ''}{doc.groups.length} turn{doc.groups.length === 1 ? '' : 's'}{doc.totals.tokens ? ` · ${tokensText(doc.totals.tokens)}` : ''}
          </Text>
        </Group>
        <Group gap={6} wrap="nowrap">
          {failures > 0 && view === 'steps' && width > 520 && (
            <Checkbox size="xs" label={`Failures only (${failures})`} checked={failuresOnly}
              onChange={(e) => setFailuresOnly(e.currentTarget.checked)} />
          )}
          {view === 'steps' && (
            <Tooltip label="Search steps">
              <Button size="compact-xs" variant={searching ? 'light' : 'default'} px={5} aria-label="Search steps" aria-pressed={searching}
                onClick={() => { setSearching(!searching); setSearch('') }}><TbSearch size={14} /></Button>
            </Tooltip>
          )}
          {tree && <ViewSwitch value={view} onChange={setView} />}
          <TranscriptDownload doc={doc} icon />
        </Group>
      </Group>
      {searching && <TextInput size="xs" autoFocus placeholder="Search steps, input and output" aria-label="Search text" value={search}
        onChange={(e) => setSearch(e.currentTarget.value)} />}
      <Paper withBorder px="xs" py={6}>
        <Stack gap={4}>
          <ReaderAnswer doc={doc} lines={2} />
          {moments.length > 0 && <ReaderMoments moments={moments} onPick={pick} chips most={width > 600 ? 6 : 3} />}
          <ReaderPrompt doc={doc} />
        </Stack>
      </Paper>
      {view === 'tree' ? <SessionTranscriptTrace sessionId={sessionId} fitHeight={fitHeight} /> : (
        <Group align="stretch" gap="sm" wrap="nowrap" style={fitHeight ? { flexGrow: 1, minHeight: 0 } : undefined}>
          <Box pos="relative" style={{ flex: '3 1 0', minWidth: 0, display: 'flex', flexDirection: 'column', minHeight: 0 }}>
            <ScrollArea h={fitHeight ? undefined : 360} type="auto" offsetScrollbars viewportRef={viewportRef}
              style={fitHeight ? { flexGrow: 1, minHeight: 0 } : undefined}
              onScrollPositionChange={() => {
                onScroll()
                const v = viewportRef.current
                if (v) setAtEnd(v.scrollHeight - v.scrollTop - v.clientHeight < 120)
              }}>
              <ReaderSteps tail now={now} older={older}
                view={{ doc, clock: true, inline, selectedId, onSelect: setSelectedId, search, failuresOnly,
                  openThinking: false }} />
            </ScrollArea>
            {!atEnd && (
              <Button size="compact-xs" radius="xl" leftSection={<TbArrowDown size={12} />}
                style={{ position: 'absolute', bottom: 8, left: '50%', transform: 'translateX(-50%)' }}
                onClick={() => viewportRef.current?.scrollTo({ top: viewportRef.current.scrollHeight })}>Newest</Button>
            )}
          </Box>
          {!inline && selected && (
            <Paper withBorder p="xs" component="section" aria-label="Step"
              style={{ flex: '2 1 0', minWidth: 0, overflow: 'auto', maxHeight: fitHeight ? undefined : 360 }}>
              <ReaderStepDetails key={selected.id} doc={doc} step={selected} />
            </Paper>
          )}
        </Group>
      )}
    </Stack>
  )
}
