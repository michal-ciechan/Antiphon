/**
 * GitHub #147: the transcript trace viewer, ported to Mantine from AgentPrism's TraceViewer,
 * TraceViewerTreeViewContainer and TraceViewerSearchAndControls (https://github.com/evilmartians/agent-prism,
 * packages/ui/src/components/TraceViewer).
 *
 * Copyright 2025 Evil Martians, Yuri Mikhin, Ivan Eltsov, Gleb Stroganov, Kirill Yakovenko. MIT License; see ./LICENSE.
 *
 * Changes from upstream: one trace (no trace list), Mantine layout instead of resizable Tailwind panels, a root summary
 * (model, tokens, cost, duration, exit code, errors, compactions, truncation), an errors-only filter, and the content
 * toggle: content is off by default and the caller refetches with `content=true` when it is turned on.
 */
import { Alert, Badge, Box, Button, Group, Skeleton, Stack, Switch, Text, TextInput, Tooltip } from '@mantine/core'
import { useMemo, useState, type ReactNode } from 'react'
import { TbAlertTriangle, TbFold, TbScissors, TbSearch } from 'react-icons/tb'
import { ApiError, getApiErrorMessage } from '../../api/client'
import { AxisTotals, CostScale, WaitMarkersStrip } from './TraceAxisParts'
import { axisPlacement, traceAxis, waitLabel, waitTitle } from './traceAxis'
import { costBasisNote, costLayout, uncostedLabel, type TraceLayout } from './traceCost'
import { TraceDetailsView } from './TraceDetailsView'
import { formatCost, formatDuration, formatTokens, TRACE_TREE_HEIGHT, type TimelineMark } from './traceFormat'
import {
  buildTranscriptTrace,
  expandableIds,
  filterErrorSpans,
  filterTranscriptSpans,
  sortTranscriptSpans,
  transcriptAxisSpans,
  visibleRows,
  type OpenTelemetryDocument,
  type TraceSummary,
  type TranscriptSpan,
} from './traceModel'
import { TraceTreeView } from './TraceTreeView'
import { useSpanCollapse, type SpanCollapse } from './useSpanCollapse'

function SummaryBar({ summary }: { summary: TraceSummary }) {
  const tokens = summary.inputTokens !== null || summary.outputTokens !== null
  return (
    <Group gap="xs" wrap="wrap" data-testid="trace-summary">
      {summary.model && (
        <Tooltip
          label={summary.models.length > 1 ? `Models used, costliest first: ${summary.models.join(', ')}` : summary.model}
          disabled={summary.models.length <= 1}
        >
          <Badge size="sm" variant="light" color="blue" tt="none" data-testid="trace-summary-model">
            {summary.model}
            {summary.models.length > 1 ? ` +${summary.models.length - 1}` : ''}
          </Badge>
        </Tooltip>
      )}
      {tokens && (
        <Text size="xs">
          {formatTokens(summary.inputTokens ?? 0)} in / {formatTokens(summary.outputTokens ?? 0)} out
        </Text>
      )}
      {summary.costUsd !== null && <Text size="xs">{formatCost(summary.costUsd)}</Text>}
      <Text size="xs">{formatDuration(summary.durationMs)}</Text>
      {summary.exitCode !== null && (
        <Text size="xs" c={summary.exitCode === 0 ? undefined : 'danger.4'} data-testid="trace-exit-code">
          exit {summary.exitCode}
        </Text>
      )}
      {summary.callStatus && summary.callStatus !== 'completed' && (
        <Badge size="sm" color="danger" variant="light">
          {summary.callStatus}
        </Badge>
      )}
      <Text size="xs" c="dimmed">
        {summary.spanCount.toLocaleString('en-US')} span{summary.spanCount === 1 ? '' : 's'}
      </Text>
      {summary.errors > 0 && (
        <Badge size="sm" color="danger" variant="light" leftSection={<TbAlertTriangle size={12} />} data-testid="trace-errors">
          {summary.errors} error{summary.errors === 1 ? '' : 's'}
          {summary.toolErrors > 0 ? ` · ${summary.toolErrors} failed tool call${summary.toolErrors === 1 ? '' : 's'}` : ''}
        </Badge>
      )}
      {summary.compactions > 0 && (
        <Badge size="sm" color="grape" variant="outline" leftSection={<TbFold size={12} />}>
          {summary.compactions} compaction{summary.compactions === 1 ? '' : 's'}
        </Badge>
      )}
      {(summary.spansOmitted ?? 0) > 0 && (
        <Badge size="sm" color="warning" variant="outline" leftSection={<TbScissors size={12} />} data-testid="trace-spans-omitted">
          {summary.spansOmitted} spans omitted
        </Badge>
      )}
      {(summary.contentSpansOmitted ?? 0) > 0 && (
        <Badge size="sm" color="warning" variant="outline" leftSection={<TbScissors size={12} />}>
          content omitted on {summary.contentSpansOmitted} spans
        </Badge>
      )}
      {summary.truncatedValues > 0 && (
        <Badge size="sm" color="warning" variant="outline" leftSection={<TbScissors size={12} />}>
          {summary.truncatedValues} value{summary.truncatedValues === 1 ? '' : 's'} truncated
        </Badge>
      )}
      {summary.transcriptTruncated && (
        <Badge size="sm" color="warning" variant="outline">
          transcript cut at capture
        </Badge>
      )}
      {summary.inProgress && (
        <Badge size="sm" color="warning" variant="light">
          in progress
        </Badge>
      )}
    </Group>
  )
}

function LoadedTrace({
  document,
  content,
  treeHeight,
  spanExtras,
  hideWaits,
  layout,
  filters,
  selection,
  collapse,
  names,
}: {
  document: OpenTelemetryDocument
  content: boolean
  treeHeight: number
  spanExtras?: SpanExtras
  hideWaits: boolean
  layout: TraceLayout
  filters?: TraceFilters
  selection?: TraceSelection
  collapse?: SpanCollapse
  names?: SpanNames
}) {
  const trace = useMemo(() => buildTranscriptTrace(document), [document])
  // GitHub #199: each span's parent, so a caller's extras can read the attributes of the spans above the selected one.
  const parents = useMemo(() => {
    const map = new Map<string, TranscriptSpan>()
    for (const span of trace.spans) for (const child of span.children) map.set(child.id, span)
    return map
  }, [trace])
  const ancestors = (span: TranscriptSpan): TranscriptSpan[] => {
    const chain: TranscriptSpan[] = []
    const seen = new Set<string>([span.id])
    for (let parent = parents.get(span.id); parent && !seen.has(parent.id); parent = parents.get(parent.id)) {
      seen.add(parent.id)
      chain.push(parent)
    }
    return chain
  }
  // GitHub #265: a caller that keeps the selected span (the run trace keeps it in the URL as `span=`) owns it; otherwise it is local
  const [localSelectedId, setLocalSelectedId] = useState<string | null>(null)
  const selectedId = selection ? selection.spanId : localSelectedId
  const setSelectedId = selection ? selection.onSpanChange : setLocalSelectedId
  // GitHub #265: a caller that keeps the search and "Errors only" (the run trace keeps them in the URL) owns them; otherwise they are local
  const [localSearch, setLocalSearch] = useState('')
  const [localErrorsOnly, setLocalErrorsOnly] = useState(false)
  const search = filters ? filters.search : localSearch
  const setSearch = filters ? filters.onSearchChange : setLocalSearch
  const errorsOnly = filters ? filters.errorsOnly : localErrorsOnly
  const setErrorsOnly = filters ? filters.onErrorsOnlyChange : setLocalErrorsOnly

  const allExpandable = useMemo(() => expandableIds(trace.roots), [trace])
  const { collapsed, toggle, expandAll, collapseAll } = useSpanCollapse(allExpandable, collapse)
  const axisSpans = useMemo(() => transcriptAxisSpans(trace.spans), [trace])
  // GitHub #216: in cost mode bars follow each span's share of the run's cost, costliest first among siblings
  const cost = useMemo(() => (layout === 'cost' ? costLayout(axisSpans) : null), [axisSpans, layout])
  const filtered = useMemo(() => {
    const searched = filterTranscriptSpans(trace.roots, search)
    const shown = errorsOnly ? filterErrorSpans(searched) : searched
    return cost ? sortTranscriptSpans(shown, (a, b) => cost.compare(a.id, b.id)) : shown
  }, [trace, search, errorsOnly, cost])
  const rows = useMemo(() => {
    const expanded = new Set(allExpandable.filter((id) => !collapsed.has(id)))
    return visibleRows(filtered, expanded)
  }, [filtered, allExpandable, collapsed])
  // GitHub #215: the time axis, with gate and wait time collapsed when `hideWaits` is on (time mode only: in cost mode
  // gates and waits have no cost and show as uncosted markers)
  const hidingWaits = hideWaits && !cost
  const axis = useMemo(() => traceAxis(axisSpans, hidingWaits), [axisSpans, hidingWaits])
  const place = (span: TranscriptSpan): TimelineMark => {
    if (cost) {
      const cell = cost.cells.get(span.id)
      const start = Math.min(100, Math.max(0, cell?.offsetPct ?? 0))
      if (!cell || cell.uncosted) {
        const label = uncostedLabel(cell?.uncosted ?? 'no-cost', span.metadata.attributes)
        return { start, width: 0, marker: { label: label.text, title: label.title } }
      }
      const note = costBasisNote(cell, cost)
      return { start, width: Math.max(0.5, Math.min(100 - start, cell.widthPct)), note: note ? { label: note.text, title: note.title } : undefined }
    }
    const { offsetPct, widthPct } = axisPlacement(axis, { start: +span.startTime, end: +span.endTime })
    const start = Math.min(100, Math.max(0, offsetPct))
    const wait = axis.hideWaits ? axis.waitOf(span.id) : undefined
    if (wait) return { start, width: 0, marker: { label: waitLabel(wait), title: waitTitle(wait), open: wait.open } }
    return { start, width: Math.max(0.5, Math.min(100 - start, widthPct)) }
  }

  const selected: TranscriptSpan | undefined = (selectedId ? trace.byId.get(selectedId) : undefined) ?? trace.roots[0]

  if (trace.spans.length === 0)
    return (
      <Text size="sm" c="dimmed">
        The trace has no spans.
      </Text>
    )

  return (
    <Stack gap="xs" miw={0}>
      <SummaryBar summary={trace.summary} />
      {cost ? (
        <CostScale layout={cost} />
      ) : (
        hidingWaits && (
          <>
            <AxisTotals axis={axis} />
            <WaitMarkersStrip axis={axis} />
          </>
        )
      )}
      <Group gap="xs" wrap="wrap">
        <TextInput
          size="xs"
          placeholder="Search spans"
          aria-label="Search spans"
          leftSection={<TbSearch size={12} />}
          value={search}
          onChange={(event) => setSearch(event.currentTarget.value)}
          style={{ flexGrow: 1, minWidth: 160 }}
        />
        <Switch size="xs" label="Errors only" checked={errorsOnly} onChange={(event) => setErrorsOnly(event.currentTarget.checked)} />
        <Button size="compact-xs" variant="subtle" onClick={expandAll}>
          Expand all
        </Button>
        <Button size="compact-xs" variant="subtle" onClick={collapseAll}>
          Collapse all
        </Button>
      </Group>
      <Group align="flex-start" gap="sm" wrap="wrap" miw={0}>
        <Box style={{ flex: '3 1 480px', minWidth: 0 }}>
          {rows.length === 0 ? (
            <Text size="xs" c="dimmed" p="sm">
              No spans match.
            </Text>
          ) : (
            <TraceTreeView
              rows={rows}
              selectedId={selected?.id ?? null}
              place={place}
              onSelect={(span) => setSelectedId(span.id)}
              onToggle={(span) => toggle(span.id)}
              height={treeHeight}
              names={names}
            />
          )}
        </Box>
        <Box style={{ flex: '2 1 320px', minWidth: 0 }}>
          {selected ? (
            <TraceDetailsView key={selected.id} span={selected} contentEnabled={content} extras={spanExtras?.(selected, ancestors(selected))}
              name={names?.(selected)} />
          ) : null}
        </Box>
      </Group>
    </Stack>
  )
}

/**
 * A caller's own content for the selected span's In/Out tab; `ancestors` are the spans above it, nearest first
 * (GitHub #199: the execution a transcript span belongs to). Null for spans it has nothing for.
 */
export type SpanExtras = (span: TranscriptSpan, ancestors: readonly TranscriptSpan[]) => ReactNode

/** What a span is called on screen ("Read RefundService.cs"). */
export type SpanNames = (span: TranscriptSpan) => string

/** GitHub #265: the span search and "Errors only" when the caller keeps them (the run trace keeps them in the URL). */
export type TraceFilters = {
  search: string
  onSearchChange: (next: string) => void
  errorsOnly: boolean
  onErrorsOnlyChange: (next: boolean) => void
}

/**
 * GitHub #265: the selected span when the caller keeps it (the run trace keeps it in the URL). Null, or an id the trace
 * does not have, selects the first span.
 */
export type TraceSelection = {
  spanId: string | null
  onSpanChange: (spanId: string) => void
}

/**
 * One OTLP trace as a span tree with a details pane. `content` is the caller's flag: it is off by default, and turning
 * it on asks the caller to refetch with `content=true` (`onContentChange`). `toolbar` adds the caller's own controls
 * (the run trace's "Include sessions"). GitHub #169: `spanExtras` adds the caller's own content to a selected span's In/Out
 * tab (the run trace's retained request and response of a model call); it returns null for spans it has nothing for.
 * GitHub #265: the caller can control the search and "Errors only" (`filters`), selected span (`selection`) and
 * collapsed parents (`collapse`). Each defaults to local state.
 */
export function TraceViewer({
  document,
  loading,
  error,
  onRetry,
  content,
  onContentChange,
  toolbar,
  treeHeight = TRACE_TREE_HEIGHT,
  emptyText = 'No trace.',
  spanExtras,
  hideWaits = false,
  layout = 'time',
  filters,
  selection,
  collapse,
  names,
}: {
  document: OpenTelemetryDocument | undefined
  loading: boolean
  error?: unknown
  onRetry?: () => void
  content: boolean
  onContentChange: (next: boolean) => void
  toolbar?: ReactNode
  treeHeight?: number
  emptyText?: string
  spanExtras?: SpanExtras
  /** GitHub #215: collapse gate and wait time out of the timeline (the run trace's "Hide waits"). */
  hideWaits?: boolean
  /** GitHub #216: `cost` sizes and orders spans by their share of the run's cost instead of by time. */
  layout?: TraceLayout
  filters?: TraceFilters
  selection?: TraceSelection
  collapse?: SpanCollapse
  /** Set by the transcript viewer's Tree: spans carry these names, and content is always on, so its switch is left out. */
  names?: SpanNames
}) {
  return (
    <Stack gap="xs" data-testid="trace-viewer" miw={0}>
      <Group gap="sm" wrap="wrap">
        {!names && (
          <Switch
            size="xs"
            checked={content}
            onChange={(event) => onContentChange(event.currentTarget.checked)}
            label="Show content"
            description="Prompts, answers, thinking and tool input and output; redacted and capped by the server"
            data-testid="trace-content-toggle"
          />
        )}
        {toolbar}
      </Group>
      {loading && !document ? (
        <Stack gap={4} data-testid="trace-loading">
          {[0, 1, 2, 3, 4].map((i) => (
            <Skeleton key={i} h={18} radius="sm" />
          ))}
        </Stack>
      ) : error && !document ? (
        error instanceof ApiError && error.status === 404 ? (
          <Text size="sm" c="dimmed">
            {emptyText}
          </Text>
        ) : (
          <Alert color="danger" variant="light" title="Could not load the trace">
            <Group gap="xs">
              <Text size="xs">{getApiErrorMessage(error, 'The trace request failed.')}</Text>
              {onRetry && (
                <Button size="compact-xs" variant="light" onClick={onRetry}>
                  Retry
                </Button>
              )}
            </Group>
          </Alert>
        )
      ) : document ? (
        <LoadedTrace
          document={document}
          content={content}
          treeHeight={treeHeight}
          spanExtras={spanExtras}
          hideWaits={hideWaits}
          layout={layout}
          filters={filters}
          selection={selection}
          collapse={collapse}
          names={names}
        />
      ) : (
        <Text size="sm" c="dimmed">
          {emptyText}
        </Text>
      )}
    </Stack>
  )
}
