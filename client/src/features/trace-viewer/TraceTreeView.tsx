/**
 * GitHub #147: the span tree, ported to Mantine from AgentPrism's TreeView, SpanCard, SpanCardBadges, SpanCardTimeline
 * and SpanCardToggle (https://github.com/evilmartians/agent-prism, packages/ui/src/components).
 *
 * Copyright 2025 Evil Martians, Yuri Mikhin, Ivan Eltsov, Gleb Stroganov, Kirill Yakovenko. MIT License; see ./LICENSE.
 *
 * Changes from upstream: Mantine components and theme colors instead of Tailwind and Radix; the recursive card list is
 * flattened to the visible rows and virtualised (`@tanstack/react-virtual`) so a 2,000+ span trace renders a window of
 * rows; badges for Antiphon's error roll-up, compaction, truncation and sub-agent markers.
 */
import { Badge, Box, Group, Text, Tooltip, UnstyledButton } from '@mantine/core'
import { useVirtualizer } from '@tanstack/react-virtual'
import { useRef, type KeyboardEvent } from 'react'
import { TbAlertTriangle, TbBolt, TbBrain, TbChevronDown, TbChevronRight, TbDatabase, TbFold, TbScissors } from 'react-icons/tb'
import {
  cacheHitLabel,
  formatDuration,
  formatSpanTokens,
  hidesZeroUsage,
  SPAN_KIND_META,
  spanCostLabel,
  spanDurationMs,
  TRACE_INDENT,
  TRACE_ROW_HEIGHT,
  TRACE_TREE_HEIGHT,
  type TimelineMark,
} from './traceFormat'
import { HATCH } from './TraceAxisParts'
import type { TraceRow, TranscriptSpan } from './traceModel'

function SpanBadges({ span }: { span: TranscriptSpan }) {
  const meta = span.metadata
  // GitHub #166: a cache hit's zeros are replaced by what the cache saved and where the answer came from.
  const hideUsage = hidesZeroUsage(meta)
  const tokens = hideUsage ? null : formatSpanTokens(span)
  const cost = hideUsage ? null : spanCostLabel(meta)
  const cacheHit = cacheHitLabel(meta)
  const compactions = meta.compactions.filter((event) => event.name === 'antiphon.compaction').length
  const truncated = meta.contentTruncated || meta.contentOmitted || meta.traceTruncated || meta.transcriptTruncated
  return (
    <Group gap={4} wrap="nowrap" style={{ flexShrink: 0 }}>
      <Badge size="xs" variant="light" color={SPAN_KIND_META[meta.kind].color}>
        {meta.subagent ? 'Sub-agent' : SPAN_KIND_META[meta.kind].label}
      </Badge>
      {tokens && (
        <Text size="xs" c="dimmed" style={{ whiteSpace: 'nowrap' }} data-testid="span-tokens">
          {tokens}
        </Text>
      )}
      {cost && (
        <Text size="xs" c={meta.costRank !== null ? 'warning.6' : 'dimmed'} fw={meta.costRank !== null ? 600 : undefined} title={cost.title}
          style={{ whiteSpace: 'nowrap' }} data-testid="span-cost">
          {cost.text}
        </Text>
      )}
      {meta.costRank !== null && (
        <Tooltip label={`The ${meta.costRank === 1 ? 'costliest' : `#${meta.costRank} costliest`} turn of this trace`}>
          <Badge size="xs" color="warning" variant="light" leftSection={<TbBolt size={10} />} data-testid="span-cost-rank">
            #{meta.costRank} cost
          </Badge>
        </Tooltip>
      )}
      {cacheHit && (
        <Badge size="xs" color="teal" variant="light" tt="none" leftSection={<TbDatabase size={10} />}
          title={meta.cacheOriginRunId ? `answered from the model cache; made in run ${meta.cacheOriginRunId}` : 'answered from the model cache'}
          data-testid="span-cache-hit">
          {cacheHit}
        </Badge>
      )}
      {(meta.thinkingText || (meta.thinkingChars ?? 0) > 0) && (
        <Badge size="xs" color="gray" variant="outline" leftSection={<TbBrain size={10} />}>
          thinking
        </Badge>
      )}
      {meta.isError && (
        <Badge size="xs" color="danger" variant="filled" leftSection={<TbAlertTriangle size={10} />} data-testid="span-failed">
          {meta.kind === 'tool' ? 'failed' : meta.errorType ?? 'error'}
        </Badge>
      )}
      {meta.descendantErrors > 0 && (
        <Tooltip label={`${meta.descendantErrors} failed span(s) below${meta.toolErrors ? `, ${meta.toolErrors} tool call(s)` : ''}`}>
          <Badge size="xs" color="danger" variant="light" data-testid="span-error-rollup">
            {meta.toolErrors > 0 ? `${meta.toolErrors} tool error${meta.toolErrors === 1 ? '' : 's'}` : `${meta.descendantErrors} below`}
          </Badge>
        </Tooltip>
      )}
      {compactions > 0 && (
        <Badge size="xs" color="grape" variant="outline" leftSection={<TbFold size={10} />} data-testid="span-compaction">
          compacted{compactions > 1 ? ` ×${compactions}` : ''}
        </Badge>
      )}
      {truncated && (
        <Badge size="xs" color="warning" variant="outline" leftSection={<TbScissors size={10} />} data-testid="span-truncated">
          {meta.contentOmitted ? 'content omitted' : meta.traceTruncated ? `${meta.spansOmitted ?? ''} spans omitted`.trim() : 'truncated'}
        </Badge>
      )}
      {meta.resultUnrecorded && (
        <Badge size="xs" color="gray" variant="outline">
          no result
        </Badge>
      )}
      {meta.inProgress && (
        <Badge size="xs" color="warning" variant="light">
          in progress
        </Badge>
      )}
    </Group>
  )
}

function Timeline({ span, mark }: { span: TranscriptSpan; mark: TimelineMark }) {
  const { start, width, marker } = mark
  return (
    <Box
      aria-hidden
      style={{
        position: 'relative',
        width: 96,
        height: 10,
        flexShrink: 0,
        borderRadius: 4,
        background: 'var(--mantine-color-default-hover)',
      }}
    >
      {marker ? (
        <Box
          style={{
            position: 'absolute',
            top: 0,
            bottom: 0,
            left: `calc(${Math.min(100, start)}% - 2px)`,
            width: 4,
            borderRadius: 1,
            backgroundImage: HATCH,
            backgroundColor: marker.open ? 'var(--mantine-color-warning-3)' : 'var(--mantine-color-gray-2)',
          }}
        />
      ) : (
        <Box
          style={{
            position: 'absolute',
            top: 2,
            bottom: 2,
            left: `${start}%`,
            width: `${width}%`,
            borderRadius: 2,
            background: span.metadata.isError
              ? 'var(--mantine-color-danger-5)'
              : `var(--mantine-color-${SPAN_KIND_META[span.metadata.kind].color}-5)`,
          }}
        />
      )}
    </Box>
  )
}

function TreeRow({
  row,
  selected,
  place,
  onSelect,
  onToggle,
  name,
}: {
  row: TraceRow
  selected: boolean
  place: (span: TranscriptSpan) => TimelineMark
  onSelect: (span: TranscriptSpan) => void
  onToggle: (span: TranscriptSpan) => void
  name: string
}) {
  const { span, depth, hasChildren, expanded } = row
  const mark = place(span)
  const onKeyDown = (event: KeyboardEvent<HTMLDivElement>) => {
    if (event.target !== event.currentTarget) return
    if (event.key === 'Enter' || event.key === ' ') {
      event.preventDefault()
      onSelect(span)
    } else if (event.key === 'ArrowRight' && hasChildren && !expanded) {
      event.preventDefault()
      onToggle(span)
    } else if (event.key === 'ArrowLeft' && hasChildren && expanded) {
      event.preventDefault()
      onToggle(span)
    }
  }
  return (
    <Box
      role="treeitem"
      aria-level={depth + 1}
      aria-expanded={hasChildren ? expanded : undefined}
      aria-selected={selected}
      aria-label={name}
      tabIndex={0}
      data-span-id={span.id}
      onClick={() => onSelect(span)}
      onKeyDown={onKeyDown}
      style={{
        height: TRACE_ROW_HEIGHT,
        display: 'flex',
        alignItems: 'center',
        gap: 6,
        paddingLeft: 4 + depth * TRACE_INDENT,
        paddingRight: 6,
        cursor: 'pointer',
        borderRadius: 4,
        background: selected ? 'var(--mantine-color-default-hover)' : undefined,
        borderLeft: span.metadata.isError ? '2px solid var(--mantine-color-danger-5)' : '2px solid transparent',
        backgroundImage: depth > 0
          ? `repeating-linear-gradient(to right, var(--mantine-color-default-border) 0 1px, transparent 1px ${TRACE_INDENT}px)`
          : undefined,
        backgroundSize: depth > 0 ? `${depth * TRACE_INDENT}px 100%` : undefined,
        backgroundPosition: '10px 0',
        backgroundRepeat: 'no-repeat',
      }}
    >
      {hasChildren ? (
        <UnstyledButton
          aria-label={`${expanded ? 'Collapse' : 'Expand'} ${name}`}
          onClick={(event) => {
            event.stopPropagation()
            onToggle(span)
          }}
          style={{ display: 'flex', flexShrink: 0 }}
        >
          {expanded ? <TbChevronDown size={14} /> : <TbChevronRight size={14} />}
        </UnstyledButton>
      ) : (
        <Box w={14} style={{ flexShrink: 0 }} />
      )}
      <Text size="xs" fw={500} truncate="end" title={name === span.title ? name : `${name} (${span.title})`} style={{ minWidth: 60, flexShrink: 1 }}>
        {name}
      </Text>
      <SpanBadges span={span} />
      <Box style={{ flexGrow: 1 }} />
      {mark.marker && (
        <Text size="xs" c={mark.marker.open ? 'warning.6' : 'dimmed'} title={mark.marker.title} data-testid="span-axis-marker"
          style={{ whiteSpace: 'nowrap', flexShrink: 0 }}>
          {mark.marker.label}
        </Text>
      )}
      {!mark.marker && mark.note && (
        <Text size="xs" c="dimmed" fs="italic" title={mark.note.title} data-testid="span-axis-note" style={{ whiteSpace: 'nowrap', flexShrink: 0 }}>
          {mark.note.label}
        </Text>
      )}
      <Timeline span={span} mark={mark} />
      <Text size="xs" c="dimmed" ta="right" w={56} style={{ flexShrink: 0, whiteSpace: 'nowrap' }}>
        {formatDuration(spanDurationMs(span))}
      </Text>
    </Box>
  )
}

/**
 * The visible rows of the tree, virtualised: only the rows in (and just around) the viewport are in the DOM, so a
 * 2,000-span trace stays responsive.
 */
export function TraceTreeView({
  rows,
  selectedId,
  place,
  onSelect,
  onToggle,
  height = TRACE_TREE_HEIGHT,
  names,
}: {
  rows: TraceRow[]
  selectedId: string | null
  /** Where each span's timeline bar sits (GitHub #215: on the re-based axis when waits are hidden). */
  place: (span: TranscriptSpan) => TimelineMark
  onSelect: (span: TranscriptSpan) => void
  onToggle: (span: TranscriptSpan) => void
  height?: number
  names?: (span: TranscriptSpan) => string
}) {
  const scrollRef = useRef<HTMLDivElement>(null)
  // TanStack Virtual returns imperative scroll/measurement functions; this component deliberately
  // owns them and does not memoize or pass the virtualizer object across a memoization boundary.
  // eslint-disable-next-line react-hooks/incompatible-library
  const virtualizer = useVirtualizer({
    count: rows.length,
    getScrollElement: () => scrollRef.current,
    estimateSize: () => TRACE_ROW_HEIGHT,
    overscan: 10,
    initialRect: { width: 0, height },
  })
  const virtualItems = virtualizer.getVirtualItems()
  const windowSize = Math.ceil(height / TRACE_ROW_HEIGHT) + 10
  const painted =
    virtualItems.length > 0
      ? virtualItems
      : rows.slice(0, windowSize).map((_, index) => ({ index, start: index * TRACE_ROW_HEIGHT }))

  return (
    <Box
      ref={scrollRef}
      data-testid="trace-tree"
      style={{ height, overflow: 'auto', border: '1px solid var(--mantine-color-default-border)', borderRadius: 6 }}
    >
      <Box
        role="tree"
        aria-label="Trace spans"
        style={{ height: virtualizer.getTotalSize() || rows.length * TRACE_ROW_HEIGHT, position: 'relative', minWidth: 520 }}
      >
        {painted.map((item) => {
          const row = rows[item.index]
          if (!row) return null
          return (
            <Box
              key={row.span.id}
              data-index={item.index}
              style={{ position: 'absolute', top: 0, left: 0, width: '100%', transform: `translateY(${item.start}px)` }}
            >
              <TreeRow
                row={row}
                selected={row.span.id === selectedId}
                place={place}
                onSelect={onSelect}
                onToggle={onToggle}
                name={names?.(row.span) ?? row.span.title}
              />
            </Box>
          )
        })}
      </Box>
    </Box>
  )
}
