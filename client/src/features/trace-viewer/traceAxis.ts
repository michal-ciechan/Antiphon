/**
 * GitHub #215: the time axis of a review run trace, with or without its gate and wait time.
 *
 * A run that went through a human gate spends hours or days in `Gate` and `Wait` nodes while the engine's own work lasts
 * minutes. With "hide waits" on, the axis is re-based: every `Gate` or `Wait` node span (by its `antiphon.node.kind`, so a
 * custom workflow's gates count too) and every gap between iterations is collapsed, the remaining work sits side by side in
 * its original order, and a span that overlaps a collapsed wait is shortened by the overlap (never dropped). Each
 * collapsed wait leaves a marker where it happened. Both trace views (Tree and Waterfall) read the same axis, so they agree
 * on the totals.
 */

/** The fields the axis (and GitHub #216's cost layout) reads from a span, in either export form (OTLP or JSONL). */
export type AxisSpan = {
  id: string
  parentId: string | null
  name: string
  /** Milliseconds since the epoch. */
  start: number
  end: number
  attributes: Record<string, unknown>
}

/** What a collapsed stretch was: a gate node, a wait node, or idle time between two iterations. */
export type WaitKind = 'gate' | 'wait' | 'gap'

export type WaitMarker = {
  /** The wait span's id, or `gap:<n>` for a gap between iterations. */
  id: string
  name: string
  kind: WaitKind
  start: number
  end: number
  durationMs: number
  /** A gate or wait still open (`antiphon.in_progress`): its end is the export time, and it is still waiting. */
  open: boolean
  /** Where it sits on the axis, milliseconds from the axis start. */
  atMs: number
}

export type TraceAxis = {
  hideWaits: boolean
  /** The earliest span start and latest span end, ms since the epoch. */
  start: number
  end: number
  wallMs: number
  /** The union of the gate and wait spans and the gaps between iterations, within the trace. */
  waitingMs: number
  /** `wallMs - waitingMs`. */
  activeMs: number
  /** The axis length: `activeMs` with waits hidden, else `wallMs`; at least 1 so it always divides. */
  totalMs: number
  /** Every gate and wait span and every gap between iterations, in time order. */
  waits: WaitMarker[]
  /** Waiting time by what was waited on (overlaps counted once, in this order: gate, wait, gap). */
  waitedBy: Record<WaitKind, number>
  /** A real time (ms since the epoch) as milliseconds from the axis start, collapsed waits removed when hidden. */
  at(time: number): number
  /** The span's wait marker when it is a gate or wait node span; undefined for any other span. */
  waitOf(spanId: string): WaitMarker | undefined
}

const WAIT_KINDS: Record<string, WaitKind> = { Gate: 'gate', Wait: 'wait' }

/** `gate` or `wait` for a span whose `antiphon.node.kind` is `Gate` or `Wait`; null for any other span. */
export function waitKindOf(attributes: Record<string, unknown>): 'gate' | 'wait' | null {
  const kind = attributes['antiphon.node.kind']
  return typeof kind === 'string' ? ((WAIT_KINDS[kind] as 'gate' | 'wait' | undefined) ?? null) : null
}

const isOpen = (attributes: Record<string, unknown>) => attributes['antiphon.in_progress'] === true || attributes['antiphon.in_progress'] === 'true'

/** An iteration span (`antiphon.iteration.trigger`, only iteration spans carry it). */
const isIteration = (span: AxisSpan) => typeof span.attributes['antiphon.iteration.trigger'] === 'string'

type Interval = { start: number; end: number }

function merge(intervals: Interval[]): Interval[] {
  const sorted = intervals.filter((i) => i.end > i.start).sort((a, b) => a.start - b.start)
  const merged: Interval[] = []
  for (const interval of sorted) {
    const last = merged[merged.length - 1]
    if (last && interval.start <= last.end) last.end = Math.max(last.end, interval.end)
    else merged.push({ ...interval })
  }
  return merged
}

const total = (intervals: Interval[]) => intervals.reduce((sum, i) => sum + (i.end - i.start), 0)

/** `intervals` minus `taken` (both merged), so each millisecond is counted for one kind only. */
function subtract(intervals: Interval[], taken: Interval[]): Interval[] {
  const out: Interval[] = []
  for (const interval of intervals) {
    let pieces = [interval]
    for (const cut of taken) {
      pieces = pieces.flatMap((piece) => {
        if (cut.end <= piece.start || cut.start >= piece.end) return [piece]
        const left = { start: piece.start, end: Math.max(piece.start, cut.start) }
        const right = { start: Math.min(piece.end, cut.end), end: piece.end }
        return [left, right].filter((p) => p.end > p.start)
      })
    }
    out.push(...pieces)
  }
  return out
}

/**
 * The trace's time axis. With `hideWaits` off it is today's wall-clock axis (`at(t) = t - start`); the waiting and active
 * totals are computed either way so a header can show them.
 */
export function traceAxis(spans: readonly AxisSpan[], hideWaits: boolean): TraceAxis {
  // a loop, not Math.min(...spread): a sessions trace can hold more spans than the argument limit
  let start = Infinity
  let end = -Infinity
  for (const span of spans) {
    start = Math.min(start, span.start)
    end = Math.max(end, span.end, span.start)
  }
  if (!Number.isFinite(start)) {
    start = 0
    end = 0
  }
  const clip = (i: Interval): Interval => ({ start: Math.max(start, i.start), end: Math.min(end, i.end) })

  const waits: WaitMarker[] = []
  const byKind: Record<WaitKind, Interval[]> = { gate: [], wait: [], gap: [] }
  for (const span of spans) {
    const kind = waitKindOf(span.attributes)
    if (!kind) continue
    const interval = clip({ start: span.start, end: Math.max(span.start, span.end) })
    byKind[kind].push(interval)
    waits.push({ id: span.id, name: span.name, kind, start: span.start, end: span.end, durationMs: Math.max(0, span.end - span.start), open: isOpen(span.attributes), atMs: 0 })
  }
  // idle time between iterations (the next push not yet in): from the latest end so far to the next iteration's start
  const iterations = spans.filter(isIteration).sort((a, b) => a.start - b.start)
  let reached = -Infinity
  for (const iteration of iterations) {
    if (Number.isFinite(reached) && iteration.start > reached) {
      const gap = clip({ start: reached, end: iteration.start })
      byKind.gap.push(gap)
      waits.push({ id: `gap:${byKind.gap.length}`, name: 'between iterations', kind: 'gap', start: gap.start, end: gap.end, durationMs: gap.end - gap.start, open: false, atMs: 0 })
    }
    reached = Math.max(reached, iteration.end)
  }

  const collapsed = merge([...byKind.gate, ...byKind.wait, ...byKind.gap])
  const gates = merge(byKind.gate)
  const waitNodes = subtract(merge(byKind.wait), gates)
  const gaps = subtract(subtract(merge(byKind.gap), gates), merge(byKind.wait))
  const waitedBy: Record<WaitKind, number> = { gate: total(gates), wait: total(waitNodes), gap: total(gaps) }

  const wallMs = Math.max(0, end - start)
  const waitingMs = total(collapsed)
  const activeMs = Math.max(0, wallMs - waitingMs)
  const at = (time: number): number => {
    const t = Math.min(end, Math.max(start, time))
    if (!hideWaits) return t - start
    let removed = 0
    for (const interval of collapsed) {
      if (interval.start >= t) break
      removed += Math.min(t, interval.end) - interval.start
    }
    return t - start - removed
  }
  for (const wait of waits) wait.atMs = at(wait.start)
  waits.sort((a, b) => a.start - b.start || a.end - b.end)
  const bySpan = new Map(waits.filter((w) => w.kind !== 'gap').map((w) => [w.id, w]))

  return {
    hideWaits,
    start,
    end,
    wallMs,
    waitingMs,
    activeMs,
    totalMs: Math.max(1, hideWaits ? activeMs : wallMs),
    waits,
    waitedBy,
    at,
    waitOf: (spanId) => bySpan.get(spanId),
  }
}

/** A span's bar on the axis, in percent of its length. A gate or wait span with waits hidden has width 0 (its marker). */
export function axisPlacement(axis: TraceAxis, span: Pick<AxisSpan, 'start' | 'end'>): { offsetPct: number; widthPct: number } {
  const from = axis.at(span.start)
  const to = axis.at(Math.max(span.start, span.end))
  // multiply first: whole milliseconds then divide exactly where they can
  return { offsetPct: (from * 100) / axis.totalMs, widthPct: (Math.max(0, to - from) * 100) / axis.totalMs }
}

/** "380 s", "5.9 min", "103.4 h": the issue's units for wall, active and waited time. */
export function formatSpan(ms: number): string {
  const s = Math.max(0, ms) / 1000
  if (s < 60) return `${s < 10 ? s.toFixed(1) : Math.round(s)} s`
  if (s < 3600) return `${(s / 60).toFixed(1)} min`
  return `${(s / 3600).toFixed(1)} h`
}

/** "human-approve · waited 103.4 h", or "· still waiting, 35.4 h so far" for a gate that is still open. */
export function waitLabel(wait: WaitMarker): string {
  return wait.open ? `${wait.name} · still waiting, ${formatSpan(wait.durationMs)} so far` : `${wait.name} · waited ${formatSpan(wait.durationMs)}`
}

/** The marker's hover text: label, kind, start and end times. */
export function waitTitle(wait: WaitMarker): string {
  const what = wait.kind === 'gate' ? 'gate' : wait.kind === 'wait' ? 'wait node' : 'idle between iterations'
  const iso = (ms: number) => (Number.isFinite(ms) ? new Date(ms).toISOString() : '?')
  return `${waitLabel(wait)}\n${what}\n${iso(wait.start)} → ${wait.open ? 'still open' : iso(wait.end)}`
}

/** "139.0 h wall · 5.9 min active · 138.9 h waiting". */
export function axisTotals(axis: TraceAxis): string {
  return `${formatSpan(axis.wallMs)} wall · ${formatSpan(axis.activeMs)} active · ${formatSpan(axis.waitingMs)} waiting`
}

/** The waited time split by what was waited on, for the totals' hover text (GitHub #194's split, by node kind). */
export function waitedByText(axis: TraceAxis): string {
  const parts: string[] = []
  if (axis.waitedBy.gate > 0) parts.push(`${formatSpan(axis.waitedBy.gate)} at gates (a person)`)
  if (axis.waitedBy.wait > 0) parts.push(`${formatSpan(axis.waitedBy.wait)} in wait nodes (the author, CI or base)`)
  if (axis.waitedBy.gap > 0) parts.push(`${formatSpan(axis.waitedBy.gap)} idle between iterations`)
  return parts.length ? `Waiting: ${parts.join('; ')}` : 'No gate or wait time'
}
