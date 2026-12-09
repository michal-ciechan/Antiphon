import { ActionIcon, Alert, Anchor, Badge, Box, Button, Drawer, Group, Loader, Stack, Text } from '@mantine/core'
import { useMemo, useState, type CSSProperties } from 'react'
import { TbChevronDown, TbChevronRight, TbExternalLink, TbTerminal2 } from 'react-icons/tb'
import { Link } from 'react-router'
import { useAgentTask } from '../../../../api/agentTasks'
import { getApiErrorMessage } from '../../../../api/client'
import { traceViewerHref, type ReviewTraceDocument } from '../../../../api/reviewTrace'
import { SessionTranscriptPanel } from '../../../agents/SessionTranscriptPanel'
import { AxisTotals, CostScale, HATCH, WaitMarkerMark, WaitMarkersStrip } from '../../../trace-viewer/TraceAxisParts'
import { traceAxis, waitLabel, waitTitle, type TraceAxis } from '../../../trace-viewer/traceAxis'
import { costLayout, type TraceLayout } from '../../../trace-viewer/traceCost'
import { formatInputTokens } from '../../../trace-viewer/traceFormat'
import { fmtCost, fmtCostExact, fmtTokens } from '../../reviewFormat'
import { buildTraceTree, fmtLatency, jsonlAxisSpans, parentSpanIds, TRACE_ROW_PAGE, visibleRows, type TraceRow, type TraceTaskRef } from './traceModel'

const LABEL_W = 300
const METRICS_W = 320
const INDENT = 14

const STATUS_COLOR: Record<TraceRow['status'], string> = {
  ok: 'var(--mantine-color-teal-6)',
  error: 'var(--mantine-color-red-6)',
  unset: 'var(--mantine-color-gray-5)',
}

function barColor(row: TraceRow): string {
  if (row.fallback && row.status === 'unset') return 'var(--mantine-color-orange-5)'
  return row.inProgress && row.status === 'unset' ? 'var(--mantine-color-blue-5)' : STATUS_COLOR[row.status]
}

/** A label next to a point on the bar track: to its right, or to its left past 60% so it stays in view. */
function beside(pct: number): CSSProperties {
  return pct > 60 ? { right: `calc(${100 - pct}% + 6px)` } : { left: `calc(${pct}% + 6px)` }
}

function hasTokens(row: TraceRow): boolean {
  return row.inputTokens !== null || row.outputTokens !== null || row.cacheReadTokens !== null || row.cacheCreationTokens !== null
}

/** GitHub #166: a cache hit that reports no tokens and no cost shows the cache-hit label instead of its zeros. */
function zeroCacheHit(row: TraceRow): boolean {
  return row.cacheHit && !row.inputTokens && !row.outputTokens && !row.cacheReadTokens && !row.cacheCreationTokens && !row.costUsd
}

function cacheHitText(row: TraceRow): string {
  const parts = ['cache hit']
  if (row.cacheSavedUsd !== null && row.cacheSavedUsd > 0) parts.push(`saved ${fmtCost(row.cacheSavedUsd)}`)
  if (row.cacheOriginRunId) parts.push(`from run ${row.cacheOriginRunId.slice(0, 8)}`)
  return parts.join(' · ')
}

function barTitle(row: TraceRow): string {
  const parts = [row.span.name, `${fmtLatency(row.latencyMs)} (${row.span.startTime} → ${row.span.endTime})`, `status ${row.status}`]
  if (row.span.status?.message) parts.push(row.span.status.message)
  // GitHub #169: a failed call's HTTP status and enumerated reason
  const http = row.span.attributes['http.response.status_code']
  const reason = row.span.attributes['antiphon.error.reason']
  if (http !== undefined || typeof reason === 'string')
    parts.push([http !== undefined ? `HTTP ${http}` : null, typeof reason === 'string' ? reason : null].filter(Boolean).join(' · '))
  if (row.fallback) parts.push(`fallback ${row.fallback}`)
  if (row.model) parts.push(`model ${row.model}`)
  if (hasTokens(row))
    parts.push(`tokens ${formatInputTokens(row.inputTokens, row.cacheReadTokens, row.cacheCreationTokens)} in / ${row.outputTokens ?? 0} out`)
  if (row.costUsd !== null) parts.push(`cost ${fmtCostExact(row.costUsd)}`)
  else if (row.turnCostUsd !== null) parts.push(`estimated cost ${fmtCostExact(row.turnCostUsd)} (price table)`)
  if (row.cacheHit) parts.push(cacheHitText(row))
  return parts.join('\n')
}

function Metrics({ row }: { row: TraceRow }) {
  const hitOnly = zeroCacheHit(row)
  const tokens = !hitOnly && hasTokens(row)
  return (
    <Group gap={8} wrap="nowrap" justify="flex-end" w={METRICS_W} style={{ flexShrink: 0 }}>
      {hitOnly && (
        <Text size="xs" c="teal" ff="monospace" data-testid="trace-cache-hit" title={row.cacheOriginRunId ? `made in run ${row.cacheOriginRunId}` : undefined}>
          {cacheHitText(row)}
        </Text>
      )}
      {tokens && (
        <Text size="xs" c="dimmed" ff="monospace" data-testid="trace-tokens" title="input (uncached + cache read + cache write) / output tokens">
          {formatInputTokens(row.inputTokens, row.cacheReadTokens, row.cacheCreationTokens)}/{fmtTokens(row.outputTokens ?? 0)}
        </Text>
      )}
      {!hitOnly && row.costUsd !== null && (
        <Text size="xs" ff="monospace" data-testid="trace-cost" title={fmtCostExact(row.costUsd)}>
          {fmtCost(row.costUsd)}
        </Text>
      )}
      {row.costUsd === null && row.turnCostUsd !== null && (
        <Text size="xs" c="dimmed" ff="monospace" data-testid="trace-cost" title={`estimated from the price table: ${fmtCostExact(row.turnCostUsd)}`}>
          ~{fmtCost(row.turnCostUsd)}
        </Text>
      )}
      {row.costUsd === null && row.turnCostUsd === null && row.turnCostSource === 'unpriced' && (
        <Text size="xs" c="dimmed" data-testid="trace-cost" title="No Review:Providers price row prices this model">
          no price
        </Text>
      )}
      <Text size="xs" ff="monospace" data-testid="trace-latency" style={{ minWidth: 52, textAlign: 'right' }}>
        {fmtLatency(row.latencyMs)}
      </Text>
    </Group>
  )
}

function TraceRowView({
  row,
  collapsed,
  onToggle,
  onOpenSession,
  axis,
}: {
  row: TraceRow
  collapsed: boolean
  onToggle: (spanId: string) => void
  onOpenSession: (task: TraceTaskRef, label: string) => void
  axis?: TraceAxis
}) {
  const latest = row.tasks.at(-1)
  return (
    <Group
      gap={6}
      wrap="nowrap"
      py={2}
      data-testid="trace-row"
      data-span-id={row.span.spanId}
      data-depth={row.depth}
      data-status={row.status}
      style={{ borderBottom: '1px solid var(--mantine-color-default-border)' }}
    >
      <Group gap={4} wrap="nowrap" w={LABEL_W} style={{ flexShrink: 0, paddingLeft: row.depth * INDENT, minWidth: 0 }}>
        {row.hasChildren ? (
          <ActionIcon
            size="xs"
            variant="subtle"
            color="gray"
            aria-label={`${collapsed ? 'Expand' : 'Collapse'} ${row.span.name}`}
            aria-expanded={!collapsed}
            onClick={() => onToggle(row.span.spanId)}
          >
            {collapsed ? <TbChevronRight size={12} /> : <TbChevronDown size={12} />}
          </ActionIcon>
        ) : (
          <Box w={18} style={{ flexShrink: 0 }} />
        )}
        <Text size="xs" truncate="end" title={row.span.name} style={{ minWidth: 0 }}>
          {row.span.name}
        </Text>
        {row.fallback && (
          <Badge
            size="xs"
            color="orange"
            variant="light"
            data-testid="trace-fallback"
            title={typeof row.span.attributes['antiphon.fallback.reason'] === 'string' ? row.span.attributes['antiphon.fallback.reason'] : row.fallback}
            style={{ flexShrink: 0 }}
          >
            fallback
          </Badge>
        )}
        {latest && (
          <ActionIcon
            size="xs"
            variant="light"
            color="indigo"
            aria-label={`Open session for ${row.span.name}`}
            title={row.tasks.length > 1 ? `Session of attempt ${latest.attempt} (of ${row.tasks.length})` : 'Reviewer session'}
            onClick={() => onOpenSession(latest, row.span.name)}
            style={{ flexShrink: 0 }}
          >
            <TbTerminal2 size={12} />
          </ActionIcon>
        )}
      </Group>
      <Box style={{ position: 'relative', flex: 1, minWidth: 120, height: 14 }}>
        {row.waitMarker && axis ? (
          <>
            <WaitMarkerMark wait={row.waitMarker} axis={axis} />
            <Text
              size="xs"
              c={row.waitMarker.open ? 'warning.6' : 'dimmed'}
              lh="14px"
              data-testid="trace-wait-label"
              title={waitTitle(row.waitMarker)}
              style={{ ...beside(row.offsetPct), position: 'absolute', whiteSpace: 'nowrap' }}
            >
              {waitLabel(row.waitMarker)}
            </Text>
          </>
        ) : row.uncosted ? (
          <>
            <Box
              data-testid="trace-uncosted-marker"
              title={`${row.span.name}\n${row.uncosted.title}`}
              style={{
                position: 'absolute',
                top: 0,
                bottom: 0,
                left: `calc(${row.offsetPct}% - 1px)`,
                width: 3,
                backgroundImage: HATCH,
                backgroundColor: 'var(--mantine-color-gray-2)',
              }}
            />
            <Text size="xs" c="dimmed" lh="14px" data-testid="trace-uncosted-label" title={row.uncosted.title} style={{ ...beside(row.offsetPct), position: 'absolute', whiteSpace: 'nowrap' }}>
              {row.uncosted.text}
            </Text>
          </>
        ) : (
          <>
            <Box
              data-testid="trace-bar"
              title={barTitle(row)}
              style={{
                position: 'absolute',
                top: 2,
                bottom: 2,
                left: `${row.offsetPct}%`,
                width: `${row.widthPct}%`,
                borderRadius: 2,
                background: barColor(row),
              }}
            />
            {row.costNote && (
              <Text size="xs" c="dimmed" fs="italic" lh="14px" data-testid="trace-cost-note" title={row.costNote.title}
                style={{ ...beside(row.offsetPct + row.widthPct), position: 'absolute', whiteSpace: 'nowrap' }}>
                {row.costNote.text}
              </Text>
            )}
          </>
        )}
      </Box>
      <Metrics row={row} />
    </Group>
  )
}

/** GitHub #124: resolves a reviewer task to its session (`GET /api/agent-tasks/{id}`) and shows the transcript. */
function ReviewerTaskSession({ taskId }: { taskId: string }) {
  const task = useAgentTask(taskId)
  const sessionId = task.data ? (task.data.summary.agentSessionId ?? task.data.session?.sessionId ?? null) : null
  return (
    <Stack gap="xs" style={{ minHeight: 0 }}>
      <Anchor component={Link} to={`/orchestrator?tab=delegations&task=${encodeURIComponent(taskId)}`} size="xs" data-testid="trace-session-task-link">
        Open the reviewer task
      </Anchor>
      {task.isLoading ? (
        <Loader size="sm" aria-label="Loading the reviewer task" />
      ) : task.error ? (
        <Alert color="red" title="Could not load the reviewer task">
          {getApiErrorMessage(task.error, 'The task could not be read.')}
        </Alert>
      ) : sessionId ? (
        <SessionTranscriptPanel key={sessionId} sessionId={sessionId} />
      ) : (
        <Text size="sm" c="dimmed">
          This reviewer task has no session.
        </Text>
      )}
    </Stack>
  )
}

/**
 * GitHub #124: a review run trace (the #112 JSONL export) as a waterfall: spans nested by parent span id, bars placed by
 * start and end relative to the trace start, with latency, tokens and cost from the span attributes and the status as
 * the bar colour. A reviewer (`invoke_agent`) row opens its task's session transcript. `viewerUrlTemplate` is
 * `Review:Trace:ViewerUrl`; without one, no external viewer link is shown.
 */
export function TraceWaterfall({
  trace,
  viewerUrlTemplate,
  hideWaits = false,
  layout = 'time',
}: {
  trace: ReviewTraceDocument
  viewerUrlTemplate?: string | null
  /** GitHub #215: collapse gate and wait time out of the axis (time layout only). */
  hideWaits?: boolean
  /** GitHub #216: `cost` sizes and orders the bars by each span's share of the run's cost. */
  layout?: TraceLayout
}) {
  const tree = useMemo(() => buildTraceTree(trace.spans), [trace.spans])
  const axisSpans = useMemo(() => jsonlAxisSpans(trace.spans), [trace.spans])
  const cost = useMemo(() => (layout === 'cost' ? costLayout(axisSpans) : undefined), [axisSpans, layout])
  // in cost mode gates and waits have no cost: they show as uncosted markers, so there is nothing to collapse
  const hidingWaits = hideWaits && !cost
  const axis = useMemo(() => traceAxis(axisSpans, hidingWaits), [axisSpans, hidingWaits])
  const [collapsed, setCollapsed] = useState<ReadonlySet<string>>(() => new Set())
  const [limit, setLimit] = useState(TRACE_ROW_PAGE)
  const [session, setSession] = useState<{ task: TraceTaskRef; label: string } | null>(null)
  const rows = useMemo(() => visibleRows(tree, collapsed, axis, cost), [tree, collapsed, axis, cost])
  const traceId = trace.header?.traceId ?? trace.spans[0]?.traceId ?? null
  const viewerHref = traceId ? traceViewerHref(viewerUrlTemplate, traceId) : null

  const toggle = (spanId: string) =>
    setCollapsed((current) => {
      const next = new Set(current)
      if (!next.delete(spanId)) next.add(spanId)
      return next
    })

  const shown = rows.slice(0, limit)
  const hidden = rows.length - shown.length

  return (
    <Stack gap="xs" data-testid="trace-waterfall">
      <Group justify="space-between" wrap="wrap" gap="xs">
        <Group gap={6} wrap="wrap">
          <Badge size="sm" variant="light" color="gray">
            {tree.spanCount} spans
          </Badge>
          {cost ? (
            <CostScale layout={cost} />
          ) : hidingWaits ? (
            <AxisTotals axis={axis} />
          ) : (
            <Text size="xs" c="dimmed">
              {fmtLatency(tree.totalMs)} end to end
            </Text>
          )}
          {traceId && (
            <Text size="xs" c="dimmed" ff="monospace" title="trace id">
              {traceId}
            </Text>
          )}
        </Group>
        <Group gap={6} wrap="wrap">
          <Button size="compact-xs" variant="subtle" onClick={() => setCollapsed(new Set())} disabled={collapsed.size === 0}>
            Expand all
          </Button>
          <Button size="compact-xs" variant="subtle" onClick={() => setCollapsed(new Set(parentSpanIds(tree)))}>
            Collapse all
          </Button>
          {viewerHref && (
            <Button
              component="a"
              href={viewerHref}
              target="_blank"
              rel="noreferrer"
              size="compact-xs"
              variant="light"
              leftSection={<TbExternalLink size={12} />}
              data-testid="trace-viewer-link"
            >
              Open in Phoenix/Langfuse
            </Button>
          )}
        </Group>
      </Group>

      {rows.length === 0 ? (
        <Text size="sm" c="dimmed">
          The trace has no spans.
        </Text>
      ) : (
        <Box style={{ overflowX: 'auto' }}>
          <Box style={{ minWidth: LABEL_W + METRICS_W + 200 }}>
            {hidingWaits && axis.waits.length > 0 && (
              <Group gap={6} wrap="nowrap" py={2}>
                <Text size="xs" c="dimmed" w={LABEL_W} style={{ flexShrink: 0 }}>
                  Collapsed waits
                </Text>
                <Box style={{ flex: 1, minWidth: 120 }}>
                  <WaitMarkersStrip axis={axis} />
                </Box>
                <Box w={METRICS_W} style={{ flexShrink: 0 }} />
              </Group>
            )}
            {shown.map((row) => (
              <TraceRowView
                key={row.span.spanId}
                row={row}
                collapsed={collapsed.has(row.span.spanId)}
                onToggle={toggle}
                onOpenSession={(task, label) => setSession({ task, label })}
                axis={axis}
              />
            ))}
          </Box>
        </Box>
      )}
      {hidden > 0 && (
        <Group gap="xs">
          <Button size="compact-xs" variant="light" onClick={() => setLimit((n) => n + TRACE_ROW_PAGE)} data-testid="trace-show-more">
            Show {Math.min(hidden, TRACE_ROW_PAGE)} more
          </Button>
          <Text size="xs" c="dimmed">
            {hidden} of {rows.length} rows not shown; collapse spans to see further down.
          </Text>
        </Group>
      )}

      <Drawer
        opened={session !== null}
        onClose={() => setSession(null)}
        position="right"
        size="xl"
        title={session ? `Session: ${session.label} (attempt ${session.task.attempt})` : 'Session'}
        closeButtonProps={{ 'aria-label': 'Close session' }}
      >
        {session && <ReviewerTaskSession key={session.task.taskId} taskId={session.task.taskId} />}
      </Drawer>
    </Stack>
  )
}
