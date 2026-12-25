import { describe, expect, test } from 'vitest'
import type { ReviewTraceSpanLine } from '../../api/reviewTrace'
import { jsonlAxisSpans } from '../review/run/trace/traceModel'
import { axisPlacement, axisTotals, traceAxis, waitLabel, type AxisSpan } from './traceAxis'
import { fixtureAxisSpans, otlpDocument, threeRoundRunSpans, type FixtureSpan } from './traceFixtures'
import { buildTranscriptTrace, otlpAxisSpans, transcriptAxisSpans } from './traceModel'

const span = (id: string, start: number, end: number, attributes: Record<string, unknown> = {}, parentId: string | null = 'root'): AxisSpan => ({
  id,
  parentId,
  name: id,
  start,
  end,
  attributes,
})

/** The fixture as JSONL span lines (the Waterfall's form). */
function jsonl(spans: FixtureSpan[]): ReviewTraceSpanLine[] {
  return fixtureAxisSpans(spans).map((s) => ({
    type: 'span',
    traceId: 't',
    spanId: s.id,
    parentSpanId: s.parentId,
    name: s.name,
    kind: 'internal',
    startTime: new Date(s.start).toISOString(),
    endTime: new Date(s.end).toISOString(),
    durationMs: s.end - s.start,
    status: { code: 'unset' },
    attributes: s.attributes,
    events: [],
  }))
}

describe('the re-based time axis that hides gate and wait time (GitHub #215)', () => {
  test('a three-round run with two long gates and a short wait: the work fills the axis and the waits become markers', () => {
    const spans = fixtureAxisSpans(threeRoundRunSpans())
    const axis = traceAxis(spans, true)

    expect(axis.wallMs).toBe(500_277_000)
    expect(axis.waitingMs).toBe(499_925_000)
    expect(axis.activeMs).toBe(axis.wallMs - axis.waitingMs)
    expect(axis.activeMs).toBe(352_000)
    expect(axis.totalMs).toBe(axis.activeMs)
    expect(axisTotals(axis)).toBe('139.0 h wall · 5.9 min active · 138.9 h waiting')

    // the third round's reviewer fan-out (91 s) takes more than 10% of the axis
    const fanOut = spans.find((s) => s.id === 'it3/review')!
    expect(axisPlacement(axis, fanOut).widthPct).toBeGreaterThan(10)
    // the root spans the whole re-based axis
    const root = axisPlacement(axis, spans.find((s) => s.id === 'run')!)
    expect(root.offsetPct).toBe(0)
    expect(root.widthPct).toBeCloseTo(100, 6)

    // no Gate or Wait span takes axis width; each is a marker labelled with its name and duration
    const waits = spans.filter((s) => s.attributes['antiphon.node.kind'] === 'Gate' || s.attributes['antiphon.node.kind'] === 'Wait')
    expect(waits).toHaveLength(3)
    for (const wait of waits) expect(axisPlacement(axis, wait).widthPct).toBe(0)
    expect(axis.waits.map(waitLabel)).toEqual([
      'await-fixes · waited 6.3 min',
      'human-approve · waited 103.4 h',
      'human-approve · still waiting, 35.4 h so far',
    ])
    expect(axis.waitedBy).toEqual({ gate: 499_545_000, wait: 380_000, gap: 0 })
    // markers sit where the waits happened, in order
    expect(axis.waits.map((w) => w.atMs)).toEqual([152_000, 225_000, 352_000])
  })

  test('the toggle off keeps the wall-clock axis, but still reports the totals', () => {
    const spans = fixtureAxisSpans(threeRoundRunSpans())
    const axis = traceAxis(spans, false)
    expect(axis.totalMs).toBe(axis.wallMs)
    const gate = spans.find((s) => s.id === 'it2/human-approve')!
    expect(axisPlacement(axis, gate).widthPct).toBeCloseTo((372_240_000 * 100) / 500_277_000, 9)
    expect(axis.activeMs).toBe(352_000)
  })

  test('a span that overlaps a collapsed wait is shortened by the overlap, not dropped', () => {
    const axis = traceAxis(
      [span('root', 0, 1000, {}, null), span('gate', 400, 700, { 'antiphon.node.kind': 'Gate' }), span('work', 300, 800), span('after', 800, 1000)],
      true,
    )
    expect(axis.activeMs).toBe(700)
    // 500 ms of work, 300 of it inside the gate: 200 ms left, starting where it did
    const work = axisPlacement(axis, { start: 300, end: 800 })
    expect(work.offsetPct).toBeCloseTo((300 * 100) / 700, 9)
    expect(work.widthPct).toBeCloseTo((200 * 100) / 700, 9)
    // the span after the gate follows on directly
    expect(axisPlacement(axis, { start: 800, end: 1000 }).offsetPct).toBeCloseTo((500 * 100) / 700, 9)
  })

  test('overlapping gate and wait spans are counted once', () => {
    const axis = traceAxis(
      [span('root', 0, 1000, {}, null), span('gate', 100, 500, { 'antiphon.node.kind': 'Gate' }), span('wait', 300, 600, { 'antiphon.node.kind': 'Wait' })],
      true,
    )
    expect(axis.waitingMs).toBe(500)
    expect(axis.waitedBy).toEqual({ gate: 400, wait: 100, gap: 0 })
  })

  test('an open gate is collapsed the same way and marked as still waiting', () => {
    const axis = traceAxis(
      [
        span('root', 0, 10_000, { 'antiphon.run.open': true }, null),
        span('work', 0, 1000),
        span('gate', 1000, 10_000, { 'antiphon.node.kind': 'Gate', 'antiphon.in_progress': true }),
      ],
      true,
    )
    expect(axis.activeMs).toBe(1000)
    expect(axis.waitOf('gate')).toMatchObject({ open: true, atMs: 1000, kind: 'gate' })
    expect(waitLabel(axis.waitOf('gate')!)).toBe('gate · still waiting, 9.0 s so far')
    expect(axis.waitOf('work')).toBeUndefined()
  })

  test('a gap between iterations is collapsed and marked; waits are found by node kind, not by name', () => {
    const iteration = (n: number) => ({ 'antiphon.iteration.trigger': n === 1 ? 'opened' : 'push', 'antiphon.iteration': n })
    const axis = traceAxis(
      [
        span('root', 0, 100_000, {}, null),
        span('iteration 1', 0, 10_000, iteration(1)),
        span('custom-hold', 5000, 10_000, { 'antiphon.node.kind': 'Wait' }, 'iteration 1'),
        span('iteration 2', 60_000, 100_000, iteration(2)),
        span('human-approve', 60_000, 70_000, { 'antiphon.node.kind': 'Code' }, 'iteration 2'),
      ],
      true,
    )
    // 5 s in the custom wait node, 50 s idle between the iterations; `human-approve` is a Code node here, so it is work
    expect(axis.waitingMs).toBe(55_000)
    expect(axis.waitedBy).toEqual({ gate: 0, wait: 5000, gap: 50_000 })
    expect(axis.waits.map((w) => [w.kind, w.name, w.atMs])).toEqual([
      ['wait', 'custom-hold', 5000],
      ['gap', 'between iterations', 5000],
    ])
    expect(axis.at(60_000)).toBe(5000)
    expect(axis.at(100_000)).toBe(45_000)
  })

  test('the Tree (OTLP) and Waterfall (JSONL) forms of one trace agree on the active total', () => {
    const fixture = threeRoundRunSpans()
    const document = otlpDocument(fixture)
    const fromTree = traceAxis(transcriptAxisSpans(buildTranscriptTrace(document).spans), true)
    const fromOtlp = traceAxis(otlpAxisSpans(document), true)
    const fromWaterfall = traceAxis(jsonlAxisSpans(jsonl(fixture)), true)
    expect(fromTree.activeMs).toBe(352_000)
    expect(fromOtlp.activeMs).toBe(352_000)
    expect(fromWaterfall.activeMs).toBe(352_000)
    expect(fromTree.waitingMs).toBe(fromWaterfall.waitingMs)
  })
})
