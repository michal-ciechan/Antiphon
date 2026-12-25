import { Badge, Button, Group, Menu, Popover, SegmentedControl, Text, Tooltip } from '@mantine/core'
import type { ReactNode } from 'react'
import { TbArrowsMaximize, TbArrowsSplit2, TbCheck, TbChevronDown, TbInfoCircle, TbLayoutRows, TbPencil } from 'react-icons/tb'
import type { ReviewIterationDto } from '../../../../api/reviewEngine'
import { shaRange, triggerLabel } from '../../reviewFormat'
import { ReviewDownloadMenu } from '../download/ReviewDownloadMenu'

interface SectionChoice {
  id: string
  title: string
  collapsed: boolean
}

/** The graph's controls on one line: which round, what is unfolded, editing, the legend and full screen. */
export function GraphToolbar({ runId, iterations, iteration, onIteration, hasSteps, draft, sections, onSection, onAllSections, agents,
  onAgents, edit, name, legend,
  hash, onFullscreen }: {
  runId: string
  iterations: { iteration: number; info?: ReviewIterationDto }[]
  iteration: number
  onIteration: (iteration: number) => void
  hasSteps: boolean
  /** A draft of the workflow is open: which graph shows, and whether it has unsaved changes. */
  draft: { view: 'draft' | 'pinned'; onView: (view: 'draft' | 'pinned') => void; dirty: boolean; comparing: boolean; onCompare: () => void;
    onDiscard: () => void } | null
  sections: SectionChoice[]
  onSection: (id: string, collapsed: boolean) => void
  onAllSections: (collapsed: boolean) => void
  /** Null when no step of this run has several workers. */
  agents: boolean | null
  onAgents: () => void
  edit: { onEdit: () => void; onValidate: () => void; validating: boolean; revisionsOpen: boolean; onRevisions: () => void }
  name: string
  /** The whole hash of the pinned graph, on hover. */
  hash: string
  legend: ReactNode
  onFullscreen?: () => void
}) {
  const shown = iterations.find((i) => i.iteration === iteration)?.info
  const rounds = iterations.map((i) => i.info?.round ?? i.iteration)
  const label = (index: number) => {
    const round = rounds[index]
    const again = rounds.slice(0, index).filter((r) => r === round).length
    return `${round}${again ? ` again${again > 1 ? ` ${again}` : ''}` : ''}`
  }
  const showsRun = draft?.view !== 'draft'
  return (
    <Group gap={8} wrap="wrap" style={{ flex: 1 }}>
      {draft && (
        <>
          <SegmentedControl size="xs" aria-label="Which graph" value={draft.view}
            onChange={(v) => draft.onView(v === 'draft' ? 'draft' : 'pinned')}
            data={[{ value: 'draft', label: 'Your draft' }, { value: 'pinned', label: 'This review' }]} />
          {draft.dirty && (
            <Tooltip label="Kept in this browser tab until you save it as a version">
              <Badge size="sm" variant="light" color="yellow" tt="none">not saved</Badge>
            </Tooltip>
          )}
        </>
      )}
      {showsRun && iterations.length > 1 && (
        <Group gap={6} wrap="nowrap">
          <Text size="xs" c="dimmed">Round</Text>
          <SegmentedControl size="xs" aria-label="Round" value={String(iteration)} onChange={(v) => onIteration(Number(v))}
            data={iterations.map((i, index) => ({ value: String(i.iteration), label: label(index) }))} />
        </Group>
      )}
      {showsRun && shown && (
        <Text size="xs" c="dimmed" visibleFrom={iterations.length > 1 ? 'sm' : undefined}>
          {iterations.length === 1 && `Round ${shown.round} · `}{triggerLabel(shown.trigger)} · <Text span size="xs" ff="monospace">
            {shaRange(shown.baseSha, shown.headSha)}</Text>
        </Text>
      )}
      {showsRun && hasSteps &&
        <ReviewDownloadMenu runId={runId} target={{ iteration }} label={`iteration ${iteration}`}
          testId="review-workflow-download-iteration" />}
      <Group gap={6} ml="auto" wrap="wrap">
        {agents !== null && (
          <Tooltip label="Show each reviewer as its own step">
            <Button size="compact-xs" variant={agents ? 'light' : 'default'} color="grape" leftSection={<TbArrowsSplit2 size={12} />}
              onClick={onAgents}
              aria-pressed={agents} data-testid="review-graph-toggle-agents">
              Each reviewer
            </Button>
          </Tooltip>
        )}
        <Menu closeOnItemClick={false} position="bottom-end" withArrow shadow="md">
          <Menu.Target>
            <Button size="compact-xs" variant="default" leftSection={<TbLayoutRows size={12} />}
              rightSection={<TbChevronDown size={11} />}>Sections</Button>
          </Menu.Target>
          <Menu.Dropdown>
            {sections.map((s) => (
              <Menu.Item key={s.id} onClick={() => onSection(s.id, !s.collapsed)} aria-label={`${s.collapsed ? 'Open' : 'Fold'} ${s.title}`}
                leftSection={<TbCheck size={13} style={{ visibility: s.collapsed ? 'hidden' : 'visible' }} />}>
                {s.title}
              </Menu.Item>
            ))}
            <Menu.Divider />
            <Menu.Item onClick={() => onAllSections(false)}>Open all</Menu.Item>
            <Menu.Item onClick={() => onAllSections(true)}>Fold all</Menu.Item>
          </Menu.Dropdown>
        </Menu>
        <Menu position="bottom-end" withArrow shadow="md" width={230}>
          <Menu.Target>
            <Button size="compact-xs" variant="default" leftSection={<TbPencil size={12} />} rightSection={<TbChevronDown size={11} />}
              loading={edit.validating}>Change</Button>
          </Menu.Target>
          <Menu.Dropdown>
            {draft ? (
              <>
                <Menu.Item onClick={draft.onCompare}>{draft.comparing ? 'Hide the comparison' : 'Compare with this review'}</Menu.Item>
                <Menu.Item color="danger" onClick={draft.onDiscard}>Discard your draft</Menu.Item>
              </>
            ) : <Menu.Item onClick={edit.onEdit}>Edit this workflow</Menu.Item>}
            <Menu.Item onClick={edit.onValidate}>Check it for mistakes</Menu.Item>
            <Menu.Item onClick={edit.onRevisions}>{edit.revisionsOpen ? 'Hide saved versions' : 'Saved versions'}</Menu.Item>
            <Menu.Label ff="monospace" title={hash}>{name}</Menu.Label>
          </Menu.Dropdown>
        </Menu>
        <Popover position="bottom-end" withArrow shadow="md" width={320}>
          <Popover.Target>
            <Button size="compact-xs" variant="default" leftSection={<TbInfoCircle size={12} />}>Legend</Button>
          </Popover.Target>
          <Popover.Dropdown>{legend}</Popover.Dropdown>
        </Popover>
        {onFullscreen && (
          <Button size="compact-xs" leftSection={<TbArrowsMaximize size={12} />} onClick={onFullscreen}
            data-testid="review-workflow-fullscreen-open">
            Full screen
          </Button>
        )}
      </Group>
    </Group>
  )
}
