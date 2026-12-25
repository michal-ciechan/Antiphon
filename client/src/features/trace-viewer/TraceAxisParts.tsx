/**
 * GitHub #215: the pieces both trace views draw when gate and wait time is hidden: the wall / active / waiting totals, the
 * strip of collapsed-wait markers along the re-based axis, and the hatched marker a collapsed gate or wait leaves in its
 * own row. GitHub #216: the cost layout's scale line.
 */
import { Box, Text, Tooltip } from '@mantine/core'
import { axisTotals, waitedByText, waitLabel, waitTitle, type TraceAxis, type WaitMarker } from './traceAxis'
import type { CostLayout } from './traceCost'
import { formatCost, formatTokens } from './traceFormat'

/** The hatch a collapsed wait (and, GitHub #216, an uncosted span) is drawn with. */
export const HATCH = 'repeating-linear-gradient(135deg, var(--mantine-color-gray-6) 0 2px, transparent 2px 4px)'

/** "139.0 h wall · 5.9 min active · 138.9 h waiting"; hovering splits the waited time by what was waited on. */
export function AxisTotals({ axis }: { axis: TraceAxis }) {
  return (
    <Tooltip label={waitedByText(axis)} multiline maw={360}>
      <Text size="xs" c="dimmed" data-testid="trace-axis-totals" data-active-ms={axis.activeMs} data-waiting-ms={axis.waitingMs}>
        {axisTotals(axis)}
      </Text>
    </Tooltip>
  )
}

/** GitHub #216: what the cost layout's bar widths mean: a share of the run's USD, or of its tokens when nothing is priced. */
export function CostScale({ layout }: { layout: CostLayout }) {
  const text =
    layout.unit === 'usd'
      ? `Cost layout: bar width is the span's share of the run's ${formatCost(layout.total)}; costliest first`
      : `Cost layout by tokens (nothing is priced): bar width is the span's share of ${formatTokens(layout.total)} tokens`
  return (
    <Text size="xs" c="dimmed" data-testid="trace-cost-scale" data-unit={layout.unit}>
      {text}
    </Text>
  )
}

/** One collapsed wait at its place on the axis: a hatched sliver (a still-open gate in the warning colour). */
export function WaitMarkerMark({ wait, axis, height = '100%' }: { wait: WaitMarker; axis: TraceAxis; height?: number | string }) {
  const left = Math.min(100, (wait.atMs * 100) / axis.totalMs)
  return (
    <Box
      data-testid="trace-wait-marker"
      data-wait-kind={wait.kind}
      data-open={wait.open || undefined}
      aria-label={waitLabel(wait)}
      title={waitTitle(wait)}
      style={{
        position: 'absolute',
        top: 0,
        height,
        left: `calc(${left}% - 2px)`,
        width: 4,
        borderRadius: 1,
        backgroundImage: HATCH,
        backgroundColor: wait.open ? 'var(--mantine-color-warning-3)' : 'var(--mantine-color-gray-2)',
        outline: '1px solid var(--mantine-color-gray-5)',
      }}
    />
  )
}

/** Every collapsed wait (and gap between iterations) along the re-based axis, each with its hover text. */
export function WaitMarkersStrip({ axis }: { axis: TraceAxis }) {
  if (!axis.hideWaits || axis.waits.length === 0) return null
  return (
    <Box
      data-testid="trace-wait-strip"
      aria-label="Collapsed waits"
      style={{ position: 'relative', height: 12, borderRadius: 3, background: 'var(--mantine-color-default-hover)' }}
    >
      {axis.waits.map((wait) => (
        <WaitMarkerMark key={wait.id} wait={wait} axis={axis} />
      ))}
    </Box>
  )
}
