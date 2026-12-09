import { describe, expect, test } from 'vitest'
import type { AxisSpan } from './traceAxis'
import { costBasisNote, costLayout, costRollUp, uncostedLabel, type CostRollUpEntry } from './traceCost'
import { fixtureAxisSpans, otlpDocument, threeRoundRunSpans } from './traceFixtures'
import { otlpAxisSpans } from './traceModel'

const span = (id: string, parentId: string | null, attributes: Record<string, unknown> = {}, start = 0): AxisSpan => ({
  id,
  parentId,
  name: id,
  start,
  end: start + 10,
  attributes,
})

describe('the cost layout (GitHub #216)', () => {
  const spans = fixtureAxisSpans(threeRoundRunSpans())
  const layout = costLayout(spans)
  const cell = (id: string) => layout.cells.get(id)!

  test('bars follow each span\'s share of the run cost: the reviewer fan-out takes 87% of the width', () => {
    expect(layout.unit).toBe('usd')
    expect(layout.total).toBeCloseTo(3.05, 9)
    expect(cell('run')).toMatchObject({ offsetPct: 0, basis: 'usd', uncosted: null })
    expect(cell('run').widthPct).toBeCloseTo(100, 9)

    const fanOut = ['it1/review', 'it2/review', 'it3/review'].reduce((sum, id) => sum + cell(id).widthPct, 0)
    expect(fanOut).toBeCloseTo((2.66 * 100) / 3.05, 6)
    expect(Math.round(fanOut)).toBe(87)
    // the rounds: $2.10, $0.44, $0.51
    expect(cell('it1').sharePct).toBeCloseTo((2.1 * 100) / 3.05, 6)
    expect(cell('it2').sharePct).toBeCloseTo((0.44 * 100) / 3.05, 6)
    expect(cell('it3').sharePct).toBeCloseTo((0.51 * 100) / 3.05, 6)
  })

  test('children are stacked under their parent, costliest first, and stay inside it', () => {
    // round 1 first (costliest), its fan-out first within it, the general reviewer first within that
    expect(cell('it1').offsetPct).toBe(0)
    expect(cell('it1/review').offsetPct).toBe(0)
    expect(cell('it1/r-general').offsetPct).toBe(0)
    expect(cell('it1/r-data-loss').offsetPct).toBeCloseTo(cell('it1/r-security').widthPct + cell('it1/r-general').widthPct, 9)
    expect(cell('it3').offsetPct).toBeCloseTo(cell('it1').widthPct, 9)
    expect(cell('it2').offsetPct).toBeCloseTo(cell('it1').widthPct + cell('it3').widthPct, 9)
    const sorted = ['it1/categorise', 'it1/review', 'it1/select', 'it1/verify', 'it1/join'].sort(layout.compare)
    expect(sorted).toEqual(['it1/review', 'it1/categorise', 'it1/verify', 'it1/select', 'it1/join'])
    for (const parent of ['it1', 'it2', 'it3', 'it1/review']) {
      const kids = spans.filter((s) => s.parentId === parent)
      const end = Math.max(...kids.map((k) => cell(k.id).offsetPct + cell(k.id).widthPct))
      expect(end).toBeLessThanOrEqual(cell(parent).offsetPct + cell(parent).widthPct + 1e-9)
    }
  })

  test('gates, waits, joins and code steps are uncosted markers with no width, told apart from a missing price', () => {
    for (const id of ['it1/await-fixes', 'it2/human-approve', 'it3/human-approve', 'it1/join', 'it1/needs-human-approval', 'it3/verify']) {
      expect(cell(id)).toMatchObject({ widthPct: 0, uncosted: 'no-cost' })
    }
    expect(uncostedLabel('no-cost', spans.find((s) => s.id === 'it2/human-approve')!.attributes)).toEqual({
      text: 'no cost',
      title: 'No model cost: a Gate step',
    })
    expect(uncostedLabel('unpriced', {}).text).toBe('no price')
  })

  test('a span with tokens but no price is sized by tokens and labelled; one with neither is uncosted', () => {
    const layout = costLayout([
      span('root', null),
      span('priced', 'root', { 'gen_ai.operation.name': 'chat', 'gen_ai.usage.cost': 1, 'gen_ai.usage.input_tokens': 900, 'gen_ai.usage.output_tokens': 100 }, 1),
      span('unpriced', 'root', { 'gen_ai.operation.name': 'chat', 'gen_ai.request.model': 'local-llm', 'gen_ai.usage.input_tokens': 400, 'gen_ai.usage.output_tokens': 100 }, 2),
      span('no-usage', 'root', { 'gen_ai.operation.name': 'chat', 'gen_ai.request.model': 'local-llm' }, 3),
      span('code', 'root', { 'antiphon.node.kind': 'Code' }, 4),
      span('cache-hit', 'root', { 'gen_ai.operation.name': 'chat', 'gen_ai.usage.cost': 0, 'antiphon.cache.status': 'hit' }, 5),
    ])
    expect(layout.unit).toBe('usd')
    expect(layout.usdPerToken).toBeCloseTo(0.001, 12)
    const unpriced = layout.cells.get('unpriced')!
    expect(unpriced).toMatchObject({ basis: 'tokens', uncosted: null })
    expect(unpriced.value).toBeCloseTo(0.5, 12)
    expect(costBasisNote(unpriced, layout)?.text).toBe('≈ by tokens')
    expect(costBasisNote(layout.cells.get('priced')!, layout)).toBeNull()
    expect(layout.total).toBeCloseTo(1.5, 12)
    expect(layout.cells.get('priced')!.widthPct).toBeCloseTo((100 * 1) / 1.5, 9)
    expect(layout.cells.get('no-usage')).toMatchObject({ uncosted: 'unpriced', widthPct: 0 })
    expect(layout.cells.get('code')).toMatchObject({ uncosted: 'no-cost', widthPct: 0 })
    expect(layout.cells.get('cache-hit')).toMatchObject({ uncosted: 'no-cost', widthPct: 0 })
    expect(uncostedLabel('no-cost', { 'antiphon.cache.status': 'hit' }).title).toBe('No model cost: a cache hit')
  })

  test('a trace with no prices at all is laid out by tokens', () => {
    const layout = costLayout([
      span('root', null),
      span('a', 'root', { 'gen_ai.usage.input_tokens': 300, 'gen_ai.usage.output_tokens': 0 }, 1),
      span('b', 'root', { 'gen_ai.usage.input_tokens': 100 }, 2),
    ])
    expect(layout.unit).toBe('tokens')
    expect(layout.total).toBe(400)
    expect(layout.cells.get('a')!.widthPct).toBe(75)
    expect(layout.cells.get('b')).toMatchObject({ offsetPct: 75, widthPct: 25 })
  })

  test('estimates below an actual cost that add up to more are scaled to fit inside it', () => {
    const layout = costLayout([
      span('root', null),
      span('reviewer', 'root', { 'gen_ai.usage.cost': 1 }, 1),
      span('turn-1', 'reviewer', { 'antiphon.turn.cost_usd': 1.5 }, 2),
      span('turn-2', 'reviewer', { 'antiphon.turn.cost_usd': 0.5 }, 3),
    ])
    expect(layout.cells.get('reviewer')!.widthPct).toBe(100)
    expect(layout.cells.get('turn-1')!.widthPct).toBe(75)
    expect(layout.cells.get('turn-2')).toMatchObject({ offsetPct: 75, widthPct: 25, basis: 'estimate' })
  })
})

describe('the cost roll-up by node, reviewer and round (GitHub #216)', () => {
  const rollUp = costRollUp(fixtureAxisSpans(threeRoundRunSpans()))
  const entry = (list: CostRollUpEntry[], name: string) => list.find((e) => e.name === name)

  test('node costs add up to the root cost with nothing counted twice', () => {
    expect(rollUp.rootUsd).toBeCloseTo(3.05, 9)
    expect(rollUp.usd).toBeCloseTo(3.05, 9)
    expect(rollUp.byNode.reduce((sum, e) => sum + (e.usd ?? 0), 0)).toBeCloseTo(rollUp.rootUsd!, 9)
    expect(rollUp.byNode.slice(0, 4).map((e) => e.name)).toEqual(['review', 'categorise', 'verify', 'select'])
    expect(entry(rollUp.byNode, 'review')).toMatchObject({ calls: 9, executions: 3, tokens: 3 * 850_000 + 3 * 8500 })
    expect(entry(rollUp.byNode, 'review')!.usd).toBeCloseTo(2.66, 9)
    expect(entry(rollUp.byNode, 'review')!.sharePct).toBeCloseTo((2.66 * 100) / 3.05, 6)
    expect(entry(rollUp.byNode, 'categorise')).toMatchObject({ calls: 3, tokens: 3 * 60_800 })
    expect(entry(rollUp.byNode, 'categorise')!.usd).toBeCloseTo(0.3, 9)
    expect(entry(rollUp.byNode, 'verify')!.usd).toBeCloseTo(0.089, 9)
    expect(entry(rollUp.byNode, 'select')).toMatchObject({ calls: 1, executions: 3 })
    expect(entry(rollUp.byNode, 'select')!.usd).toBeCloseTo(0.001, 9)
    // uncosted nodes are listed, not dropped
    expect(entry(rollUp.byNode, 'human-approve')).toMatchObject({ usd: null, calls: 0, executions: 2 })
  })

  test('per reviewer across rounds, and the same split per round', () => {
    expect(rollUp.byReviewer.map((e) => e.name)).toEqual(['general', 'data-loss', 'security'])
    expect(entry(rollUp.byReviewer, 'general')!.usd).toBeCloseTo(1.18, 9)
    expect(entry(rollUp.byReviewer, 'data-loss')!.usd).toBeCloseTo(0.78, 9)
    expect(entry(rollUp.byReviewer, 'security')).toMatchObject({ calls: 3, executions: 3 })
    expect(entry(rollUp.byReviewer, 'security')!.usd).toBeCloseTo(0.7, 9)

    expect(rollUp.rounds.map((r) => r.round)).toEqual([1, 2, 3])
    expect(rollUp.rounds.map((r) => r.usd)).toEqual([expect.closeTo(2.1, 9), expect.closeTo(0.44, 9), expect.closeTo(0.51, 9)])
    const [first] = rollUp.rounds
    expect(entry(first.byNode, 'review')!.usd).toBeCloseTo(1.83, 9)
    expect(entry(first.byReviewer, 'general')!.usd).toBeCloseTo(0.8, 9)
    expect(first.sharePct).toBeCloseTo((2.1 * 100) / 3.05, 6)
  })

  test('the OTLP form rolls up the same', () => {
    const otlp = costRollUp(otlpAxisSpans(otlpDocument(threeRoundRunSpans())))
    expect(otlp.byNode.map((e) => [e.name, e.calls])).toEqual(rollUp.byNode.map((e) => [e.name, e.calls]))
    expect(otlp.usd).toBeCloseTo(3.05, 9)
  })
})
