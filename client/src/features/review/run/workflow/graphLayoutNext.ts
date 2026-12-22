import type { WorkflowEdgeDto, WorkflowGraphDto } from '../../../../api/reviewEngine'
import { routeEdges, type Point, type Rect } from './edgeRouter'
import {
  NODE_H, NODE_W, agentNodeId, layoutBackEdges, layoutWorkflow, parseNodeId, sectionNodeId,
  type Dir, type LaidEdge, type LaidNode, type LaidSection,
} from './workflowLayout'

/**
 * Suggestion `run-graph`: the same sections and steps, packed closer. Sections run in turn left to right and right to left, share a row
 * where they
 * fit, and spread over its width. A fan-out's worker sits between it and what follows. Lines are drawn by `routeEdges`, so none runs
 * through a step.
 */

export interface RoutedEdge extends LaidEdge {
  points: Point[]
  /** The middle of its label. */
  labelAt: Point | null
}

export interface NextLayout {
  nodes: LaidNode[]
  sections: LaidSection[]
  edges: RoutedEdge[]
}

const PAD = 14
const HEADER = 26
const GUTTER = 50
const ROW_GAP = 34
const BAND_GAP_X = 70
const BAND_GAP_Y = 44
const BOX_W = 300
const BOX_H = 76
/** The narrowest a full row may be, so a few folded sections still share one. */
const MIN_WIDTH = 1290
const CHAR_W = 5.7
export const LABEL_H = 16

/** Loop labels also carry a count, such as "↺ 1/20 push". */
const labelText = (e: LaidEdge) => (e.isBackEdge ? `↺ 10/${e.maxIterations ?? '∞'} ${e.label ?? ''}` : (e.label ?? ''))
export const labelWidth = (text: string) => text.length * CHAR_W + 12

interface Band {
  id: string
  title: string
  nodeIds: string[]
  collapsed: boolean
  /** Rows of columns; more than one when the band is folded to fit a narrow screen. */
  blocks: { cols: string[][]; rows: number }[]
  rowOf: Map<string, number>
  gutter: number
  width: number
  height: number
}

/** The worker a fan-out starts, when the graph draws no line to it itself. */
function workerOf(graph: WorkflowGraphDto, stepId: string): string | null {
  const step = graph.nodes.find((n) => n.id === stepId)
  if (step?.kind !== 'FanOut') return null
  const worker = typeof step.params.node === 'string' ? step.params.node : 'reviewer'
  if (!graph.nodes.some((n) => n.id === worker) || graph.edges.some((e) => e.from === worker || e.to === worker)) return null
  const home = graph.sections.find((s) => s.nodeIds.includes(stepId))
  return home?.nodeIds.includes(worker) ? worker : null
}

export function layoutWorkflowNext(
  graph: WorkflowGraphDto,
  collapsed: ReadonlySet<string>,
  expanded: ReadonlyMap<string, string[]> = new Map(),
  /** The most steps side by side; a phone folds a longer section onto more rows. */
  perRow = Infinity,
): NextLayout {
  const base = layoutWorkflow(graph, collapsed, expanded)
  const back = layoutBackEdges(graph)
  const span = (id: string) => Math.max(1, expanded.get(id)?.length ?? 1)
  const workers = new Map<string, string>()
  for (const n of graph.nodes) {
    const worker = workerOf(graph, n.id)
    if (worker) workers.set(n.id, worker)
  }

  // the bands of the graph, loose steps last (as layoutWorkflow has them)
  const inSection = new Set(graph.sections.flatMap((s) => s.nodeIds))
  const known = new Set(graph.nodes.map((n) => n.id))
  const taken = new Set<string>()
  const groups = [
    ...graph.sections.map((s) =>
      ({ id: s.id, title: s.title, nodeIds: s.nodeIds.filter((id) => known.has(id) && !taken.has(id) && taken.add(id)) })),
    { id: '', title: '', nodeIds: graph.nodes.filter((n) => !inSection.has(n.id)).map((n) => n.id) },
  ].filter((g) => g.id !== '' || g.nodeIds.length > 0)

  const bands: Band[] = groups.map((g) => {
    if (collapsed.has(g.id)) return { ...g, collapsed: true, blocks: [], rowOf: new Map(), gutter: 0, width: BOX_W, height: BOX_H }
    const members = new Set(g.nodeIds)
    const steps: [string, string][] = []
    for (const e of graph.edges) {
      if (back.has(e) || e.from === e.to || !members.has(e.from) || !members.has(e.to)) continue
      const worker = workers.get(e.from)
      if (worker) steps.push([e.from, worker], [worker, e.to])
      else steps.push([e.from, e.to])
    }
    const preds = new Map<string, string[]>()
    for (const [a, b] of steps) preds.set(b, [...(preds.get(b) ?? []), a])
    const layer = new Map<string, number>()
    const depth = (id: string, seen: Set<string>): number => {
      const have = layer.get(id)
      if (have !== undefined) return have
      if (seen.has(id)) return 0
      seen.add(id)
      const d = Math.max(-1, ...(preds.get(id) ?? []).map((p) => depth(p, seen))) + 1
      layer.set(id, d)
      return d
    }
    for (const id of g.nodeIds) depth(id, new Set())
    const count = Math.max(0, ...layer.values()) + 1
    const cols: string[][] = Array.from({ length: count }, () => [])
    for (const id of g.nodeIds) cols[layer.get(id)!].push(id)

    const blocks: Band['blocks'] = []
    for (let c = 0; c < count; c += Math.min(perRow, count)) blocks.push({ cols: cols.slice(c, c + Math.min(perRow, count)), rows: 1 })
    const rowOf = new Map<string, number>()
    for (const block of blocks) {
      for (const ids of block.cols) {
        const wish = (id: string) => {
          const ps = (preds.get(id) ?? []).filter((p) => rowOf.has(p) && block.cols.some((c) => c.includes(p)))
          return ps.length ? ps.reduce((sum, p) => sum + rowOf.get(p)!, 0) / ps.length : 0
        }
        ids.sort((a, b) => wish(a) - wish(b))
        let row = 0
        for (const id of ids) {
          rowOf.set(id, row)
          row += span(id)
        }
        block.rows = Math.max(block.rows, row)
      }
      // a step beside its several agents stands at their middle
      if (block.cols.some((ids) => ids.some((id) => span(id) > 1)))
        for (const ids of block.cols) if (ids.length === 1 && span(ids[0]) === 1) rowOf.set(ids[0], (block.rows - 1) / 2)
    }
    const widest = Math.max(0,
      ...graph.edges.filter((e) => !back.has(e) && e.label && members.has(e.from) && members.has(e.to)).map((e) => labelWidth(e.label!)))
    const gutter = Math.max(GUTTER, widest ? widest + 26 : 0)
    const most = Math.max(...blocks.map((b) => b.cols.length))
    const rows = blocks.reduce((sum, b) => sum + b.rows, 0)
    return {
      ...g, collapsed: false, blocks, rowOf, gutter,
      width: most * NODE_W + (most - 1) * gutter + 2 * PAD,
      height: HEADER + PAD + rows * NODE_H + (rows - 1) * ROW_GAP + PAD,
    }
  })

  const total = perRow === Infinity ? Math.max(MIN_WIDTH, ...bands.map((b) => b.width)) : Math.max(...bands.map((b) => b.width))
  const lines: Band[][] = []
  for (const b of bands) {
    const line = lines.at(-1)
    const used = line?.reduce((sum, x) => sum + x.width + BAND_GAP_X, 0) ?? 0
    if (line && used + b.width <= total) line.push(b)
    else lines.push([b])
  }

  const nodes: LaidNode[] = []
  const sections: LaidSection[] = []
  const defs = new Map(graph.nodes.map((n) => [n.id, n]))
  let y = 0
  lines.forEach((line, i) => {
    const dir: Dir = i % 2 === 0 ? 'ltr' : 'rtl'
    let spare = total - line.reduce((sum, b) => sum + b.width, 0) - BAND_GAP_X * (line.length - 1)
    // spread the steps over the row before leaving a hole at its end
    for (const b of line) {
      const gaps = Math.max(0, ...b.blocks.map((x) => x.cols.length - 1))
      if (gaps === 0) continue
      const more = Math.min(line.length > 1 ? 30 : 110, spare / gaps)
      b.gutter += more
      b.width += more * gaps
      spare -= more * gaps
    }
    const between = BAND_GAP_X + (line.length > 1 ? spare / (line.length - 1) : 0)
    let x = dir === 'ltr' ? 0 : total
    for (const b of line) {
      const left = dir === 'ltr' ? x : x - b.width
      x = dir === 'ltr' ? x + b.width + between : x - b.width - between
      // a folded section stands level with the middle of its neighbour
      const tallest = Math.max(...line.map((l) => l.height))
      const top = b.collapsed ? y + (tallest - b.height) / 2 : y
      if (b.id) sections.push({ id: b.id, title: b.title, nodeIds: b.nodeIds, collapsed: b.collapsed, x: left, y: top, width: b.width,
        height: b.height, dir })
      let blockTop = top + HEADER + PAD
      b.blocks.forEach((block, k) => {
        const blockDir: Dir = (k % 2 === 0) === (dir === 'ltr') ? 'ltr' : 'rtl'
        block.cols.forEach((ids, c) => {
          const nx = blockDir === 'ltr' ? left + PAD + c * (NODE_W + b.gutter) : left + b.width - PAD - NODE_W - c * (NODE_W + b.gutter)
          for (const id of ids) {
            const ny = blockTop + b.rowOf.get(id)! * (NODE_H + ROW_GAP)
            const node = { def: defs.get(id)!, x: nx, dir: blockDir, sectionId: b.id || null, stepId: id }
            const items = expanded.get(id)
            if (items?.length) items.forEach((item, n) =>
              nodes.push({ ...node, id: agentNodeId(id, item), y: ny + n * (NODE_H + ROW_GAP), item }))
            else nodes.push({ ...node, id, y: ny, item: null })
          }
        })
        blockTop += block.rows * (NODE_H + ROW_GAP)
      })
    }
    y += Math.max(...line.map((b) => b.height)) + BAND_GAP_Y
  })

  const edges = throughWorkers(base.edges, workers, expanded, nodes)
  const boxes = new Map<string, Rect>(nodes.map((n) => [n.id, { x: n.x, y: n.y, width: NODE_W, height: NODE_H }]))
  const dirs = new Map<string, Dir>(nodes.map((n) => [n.id, n.dir]))
  for (const s of sections) {
    if (!s.collapsed) continue
    boxes.set(sectionNodeId(s.id), s)
    dirs.set(sectionNodeId(s.id), s.dir)
  }
  const titles: Rect[] = sections.filter((s) => !s.collapsed).flatMap((s) => [
    { x: s.x + 6, y: s.y + 2, width: s.title.length * 8 + 130, height: HEADER - 6 },
    { x: s.x + s.width - 34, y: s.y, width: 30, height: HEADER },
  ])
  const routes = routeEdges(boxes, edges.map((e) => ({
    id: e.id, source: e.source, target: e.target, loop: e.isBackEdge, sourceDir: dirs.get(e.source) ?? 'ltr',
      targetDir: dirs.get(e.target) ?? 'ltr',
  })), titles)
  const routed = edges.map((e) => ({ ...e, points: routes.get(e.id) ?? [], labelAt: null as Point | null }))
  placeLabels(routed, [...boxes.values()], titles)
  return { nodes, sections, edges: routed }
}

/** A line from a fan-out to what follows goes through its worker, as the work does. */
function throughWorkers(
  edges: LaidEdge[], workers: ReadonlyMap<string, string>, expanded: ReadonlyMap<string, string[]>, nodes: readonly LaidNode[],
): LaidEdge[] {
  const shown = new Set(nodes.map((n) => n.id))
  const out: LaidEdge[] = []
  const linked = new Set<string>()
  for (const e of edges) {
    const worker = workers.get(parseNodeId(e.source).stepId)
    const agents = worker ? (expanded.get(worker)?.map((item) => agentNodeId(worker, item)) ?? [worker]).filter((id) => shown.has(id)) : []
    if (!worker || agents.length === 0 || !shown.has(e.source) || e.isBackEdge) {
      out.push(e)
      continue
    }
    for (const agent of agents) {
      const start: WorkflowEdgeDto = { from: e.source, to: worker, label: null, maxIterations: null, isBackEdge: false }
      const id = `w:${e.source}>${agent}`
      if (!linked.has(id)) out.push({ ...e, id, target: agent, members: [start], label: null })
      linked.add(id)
      out.push({ ...e, id: `${e.id}:${agent}`, source: agent })
    }
  }
  return out
}

const overlaps = (a: Rect, b: Rect) => a.x < b.x + b.width && b.x < a.x + a.width && a.y < b.y + b.height && b.y < a.y + a.height

/** Each label sits on its own line, off every step and every other label, near where the line starts. */
function placeLabels(edges: RoutedEdge[], boxes: Rect[], titles: Rect[]) {
  const segments = edges.flatMap((e) => e.points.slice(1).map((p, i) => ({ e, a: e.points[i], b: p })))
  const placed: Rect[] = []
  const wanting = edges.filter((e) => (e.isBackEdge || e.label) && e.points.length > 1)
  for (const e of wanting) {
    const width = labelWidth(labelText(e))
    let best: { at: Point; rect: Rect; cost: number } | null = null
    let walked = 0
    for (let i = 1; i < e.points.length; i++) {
      const a = e.points[i - 1]
      const b = e.points[i]
      const long = Math.abs(b.x - a.x) + Math.abs(b.y - a.y)
      const flat = a.y === b.y
      for (let d = 10; d <= long - 6; d += 10) {
        const at = { x: a.x + Math.sign(b.x - a.x) * d, y: a.y + Math.sign(b.y - a.y) * d }
        const rect = { x: at.x - width / 2, y: at.y - LABEL_H / 2, width, height: LABEL_H }
        let cost = (walked + d) * 0.05 + (flat ? 0 : 8)
        if (flat && (d < width / 2 + 4 || long - d < width / 2 + 8)) cost += 14
        cost += boxes.filter((r) => overlaps(r, rect)).length * 2000
        cost += placed.filter((r) => overlaps(r, rect)).length * 2000
        cost += titles.filter((r) => overlaps(r, rect)).length * 200
        for (const s of segments) {
          if (s.e === e) continue
          const line = { x: Math.min(s.a.x, s.b.x) - 1, y: Math.min(s.a.y, s.b.y) - 1, width: Math.abs(s.a.x - s.b.x) + 2,
            height: Math.abs(s.a.y - s.b.y) + 2 }
          if (!overlaps(line, rect)) continue
          // on a stretch two lines share, nobody could tell whose label it is
          cost += (flat ? s.a.y === s.b.y && s.a.y === at.y : s.a.x === s.b.x && s.a.x === at.x) ? 400 : 30
        }
        if (!best || cost < best.cost) best = { at, rect, cost }
      }
      walked += long
    }
    if (best) {
      e.labelAt = best.at
      placed.push(best.rect)
    }
  }
}
