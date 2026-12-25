import { describe, expect, it } from 'vitest'
import { DEFAULT_WORKFLOW } from '../../fake/workflowSeed'
import type { Point } from './edgeRouter'
import { LABEL_H, labelWidth, layoutWorkflowNext, type NextLayout } from './graphLayoutNext'
import { NODE_H, NODE_W, sectionNodeId } from './workflowLayout'

const boxesOf = (l: NextLayout) => [
  ...l.nodes.map((n) => ({ id: n.id, x: n.x, y: n.y, width: NODE_W, height: NODE_H })),
  ...l.sections.filter((s) => s.collapsed).map((s) => ({ ...s, id: sectionNodeId(s.id) })),
]
const segmentsOf = (points: Point[]) => points.slice(1).map((b, i) => ({ a: points[i], b }))
const range = (p: number, q: number) => [Math.min(p, q), Math.max(p, q)]

function through(l: NextLayout): string[] {
  const found: string[] = []
  for (const e of l.edges)
    for (const { a, b } of segmentsOf(e.points))
      for (const r of boxesOf(l)) {
        const [x1, x2] = range(a.x, b.x)
        const [y1, y2] = range(a.y, b.y)
        if (x1 < r.x + r.width - 0.5 && x2 > r.x + 0.5 && y1 < r.y + r.height - 0.5 && y2 > r.y + 0.5) found.push(`${e.id} through ${r.id}`)
      }
  return found
}

/** Pairs that lie on each other without sharing an end, and how often lines cross. */
function between(l: Pick<NextLayout, 'edges'>): { onTop: string[]; crossings: number } {
  const onTop: string[] = []
  let crossings = 0
  l.edges.forEach((e, i) => {
    for (const f of l.edges.slice(i + 1)) {
      if (e.target === f.target || e.source === f.source) continue
      for (const s of segmentsOf(e.points))
        for (const t of segmentsOf(f.points)) {
          const flatS = s.a.y === s.b.y
          const flatT = t.a.y === t.b.y
          if (flatS !== flatT) {
            const [h, v] = flatS ? [s, t] : [t, s]
            const [x1, x2] = range(h.a.x, h.b.x)
            const [y1, y2] = range(v.a.y, v.b.y)
            if (v.a.x > x1 && v.a.x < x2 && h.a.y > y1 && h.a.y < y2) crossings++
          } else if (flatS ? s.a.y === t.a.y : s.a.x === t.a.x) {
            const [p1, p2] = flatS ? range(s.a.x, s.b.x) : range(s.a.y, s.b.y)
            const [q1, q2] = flatS ? range(t.a.x, t.b.x) : range(t.a.y, t.b.y)
            if (Math.min(p2, q2) - Math.max(p1, q1) > 1) onTop.push(`${e.id} on ${f.id}`)
          }
        }
    }
  })
  return { onTop, crossings }
}

const cases: [string, string[], Map<string, string[]>, number][] = [
  ['as the workflow opens', ['branch'], new Map(), Infinity],
  ['everything open', [], new Map(), Infinity],
  ['everything folded', ['intake', 'review', 'decide', 'branch'], new Map(), Infinity],
  ['with each reviewer', ['branch'], new Map([['reviewer', ['security', 'concurrency', 'data', 'general']]]), Infinity],
  ['on a phone', ['branch'], new Map(), 2],
]

describe('the workflow graph, drawn closer', () => {
  it.each(cases)('%s: no line runs through a step or along another line', (_, folded, agents, perRow) => {
    const l = layoutWorkflowNext(DEFAULT_WORKFLOW, new Set(folded), agents, perRow)
    expect(l.edges.filter((e) => e.points.length < 2).map((e) => e.id)).toEqual([])
    expect(through(l)).toEqual([])
    expect(between(l).onTop).toEqual([])
  })

  it('crosses few lines', () => {
    expect(between(layoutWorkflowNext(DEFAULT_WORKFLOW, new Set(['branch']))).crossings).toBeLessThanOrEqual(8)
  })

  it('keeps every label off the steps and off other labels', () => {
    const l = layoutWorkflowNext(DEFAULT_WORKFLOW, new Set(['branch']))
    const labels = l.edges.filter((e) => e.label && e.labelAt).map((e) => {
      const width = labelWidth(e.label!)
      return { id: e.id, x: e.labelAt!.x - width / 2, y: e.labelAt!.y - LABEL_H / 2, width, height: LABEL_H }
    })
    const hits = labels.flatMap((a, i) => [...boxesOf(l), ...labels.slice(i + 1)]
      .filter((b) => a.x < b.x + b.width && b.x < a.x + a.width && a.y < b.y + b.height && b.y < a.y + a.height)
        .map((b) => `${a.id} on ${b.id}`))
    expect(labels.length).toBeGreaterThan(8)
    expect(hits).toEqual([])
  })

  it('runs the reviewers between the fan-out and what follows', () => {
    const l = layoutWorkflowNext(DEFAULT_WORKFLOW, new Set(['branch']))
    const x = (id: string) => l.nodes.find((n) => n.id === id)!.x
    expect(x('review')).toBeGreaterThan(x('reviewer'))
    expect(x('reviewer')).toBeGreaterThan(x('collate'))
    expect(l.edges.some((e) => e.source === 'review' && e.target === 'collate')).toBe(false)
  })
})
