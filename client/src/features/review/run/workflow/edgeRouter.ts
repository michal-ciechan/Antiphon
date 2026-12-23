/**
 * Draws edges between boxes as right-angled lines on a grid. A line never enters a box, never lies on top of a line it has nothing to do
 * with,
 * and crosses others only when the way round is much longer. Lines into the same target may join, which keeps loops back to the start to
 * one trunk.
 */

export interface Point {
  x: number
  y: number
}
export interface Rect {
  x: number
  y: number
  width: number
  height: number
}
export interface RouteRequest {
  id: string
  source: string
  target: string
  /** Which way the flow runs at each end: the cheap side to leave from and to enter by. */
  sourceDir: 'ltr' | 'rtl'
  targetDir: 'ltr' | 'rtl'
  /** Loops may join each other on the way to one target. */
  loop: boolean
}

export const GRID = 10
const CLEAR = 6
const BEND = 28
const CROSS = 90
const TOUCH = 120
const JOINED = 0.6
const DX = [1, 0, -1, 0]
const DY = [0, 1, 0, -1]

class Heap {
  private keys: number[] = []
  private values: number[] = []
  get size() {
    return this.keys.length
  }
  push(key: number, value: number) {
    const { keys, values } = this
    let i = keys.length
    while (i > 0) {
      const p = (i - 1) >> 1
      if (keys[p] <= key) break
      keys[i] = keys[p]
      values[i] = values[p]
      i = p
    }
    keys[i] = key
    values[i] = value
  }
  pop(): number {
    const { keys, values } = this
    const top = values[0]
    const key = keys.pop()!
    const value = values.pop()!
    const n = keys.length
    if (n > 0) {
      let i = 0
      for (;;) {
        let c = 2 * i + 1
        if (c >= n) break
        if (c + 1 < n && keys[c + 1] < keys[c]) c++
        if (keys[c] >= key) break
        keys[i] = keys[c]
        values[i] = values[c]
        i = c
      }
      keys[i] = key
      values[i] = value
    }
    return top
  }
}

interface Port {
  cell: number
  /** direction of travel out of the box (for a source) or into it (for a target) */
  dir: number
  cost: number
  at: Point
}

/** `avoid` are areas to keep clear of where possible, such as section titles. */
export function routeEdges(
  boxes: ReadonlyMap<string, Rect>, requests: readonly RouteRequest[], avoid: readonly Rect[] = [],
): Map<string, Point[]> {
  const rects = [...boxes.values()]
  const out = new Map<string, Point[]>()
  if (rects.length === 0) return out
  const margin = 8 * GRID
  const snap = (v: number) => Math.floor(v / GRID) * GRID
  const x0 = snap(Math.min(...rects.map((r) => r.x)) - margin)
  const y0 = snap(Math.min(...rects.map((r) => r.y)) - margin)
  const cols = Math.ceil((Math.max(...rects.map((r) => r.x + r.width)) + margin - x0) / GRID) + 1
  const rows = Math.ceil((Math.max(...rects.map((r) => r.y + r.height)) + margin - y0) / GRID) + 1
  const cells = cols * rows
  const xOf = (c: number) => x0 + (c % cols) * GRID
  const yOf = (c: number) => y0 + Math.floor(c / cols) * GRID

  const blocked = new Uint8Array(cells)
  const soft = new Uint8Array(cells)
  const paint = (r: Rect, pad: number, grid: Uint8Array, value: number) => {
    for (let gy = Math.max(0, Math.ceil((r.y - pad - y0) / GRID)); gy < rows && y0 + gy * GRID <= r.y + r.height + pad; gy++)
      for (let gx = Math.max(0, Math.ceil((r.x - pad - x0) / GRID)); gx < cols &&
        x0 + gx * GRID <= r.x + r.width + pad; gx++) grid[gy * cols + gx] = value
  }
  for (const r of rects) paint(r, CLEAR - 0.01, blocked, 1)
  for (const r of avoid) paint(r, 0, soft, 1)

  /** Edges (by request index) that use the step right of, or below, a cell, and those that pass or stop at a cell. */
  const right: (number[] | undefined)[] = new Array(cells)
  const below: (number[] | undefined)[] = new Array(cells)
  const flat: (number[] | undefined)[] = new Array(cells)
  const upright: (number[] | undefined)[] = new Array(cells)
  const mark = (grid: (number[] | undefined)[], cell: number, edge: number) => {
    const users = grid[cell]
    if (!users) grid[cell] = [edge]
    else if (!users.includes(edge)) users.push(edge)
  }
  const mayJoin = (a: number, b: number) => {
    const p = requests[a]
    const q = requests[b]
    return p.loop === q.loop && (p.target === q.target || (!p.loop && p.source === q.source))
  }
  const strangers = (users: number[] | undefined, me: number) => (users ? users.reduce((n, u) => n + (mayJoin(u, me) ? 0 : 1), 0) : 0)

  const portsOf = (r: Rect, dir: 'ltr' | 'rtl', leaving: boolean): Port[] => {
    const ports: Port[] = []
    const front = leaving === (dir === 'ltr') ? 0 : 2
    const add = (gx: number, gy: number, side: number, cost: number, at: Point) => {
      if (gx < 0 || gy < 0 || gx >= cols || gy >= rows) return
      const cell = gy * cols + gx
      if (!blocked[cell]) ports.push({ cell, dir: leaving ? side : (side + 2) % 4, cost, at })
    }
    const cx = r.x + r.width / 2
    const cy = r.y + r.height / 2
    const sideCost = (side: number) => (side === front ? 0 : side % 2 === 1 ? 14 : 70)
    for (const side of [0, 2]) {
      const edgeX = side === 0 ? r.x + r.width : r.x
      const gx = side === 0 ? Math.ceil((edgeX + CLEAR - x0) / GRID) : Math.floor((edgeX - CLEAR - x0) / GRID)
      for (let gy = Math.ceil((r.y + 10 - y0) / GRID); y0 + gy * GRID <= r.y + r.height - 10; gy++) {
        const y = y0 + gy * GRID
        add(gx, gy, side, sideCost(side) + Math.abs(y - cy) * 0.5, { x: edgeX, y })
      }
    }
    for (const side of [1, 3]) {
      const edgeY = side === 1 ? r.y + r.height : r.y
      const gy = side === 1 ? Math.ceil((edgeY + CLEAR - y0) / GRID) : Math.floor((edgeY - CLEAR - y0) / GRID)
      for (let gx = Math.ceil((r.x + 16 - x0) / GRID); x0 + gx * GRID <= r.x + r.width - 16; gx++) {
        const x = x0 + gx * GRID
        add(gx, gy, side, sideCost(side) + Math.abs(x - cx) * 0.12, { x, y: edgeY })
      }
    }
    return ports
  }

  const states = cells * 4
  const best = new Float64Array(states)
  const from = new Int32Array(states)
  const goal = new Int32Array(states)

  const route = (me: number): Point[] | null => {
    const request = requests[me]
    const a = boxes.get(request.source)
    const b = boxes.get(request.target)
    if (!a || !b) return null
    const starts = portsOf(a, request.sourceDir, true)
    const ends = portsOf(b, request.targetDir, false)
    best.fill(Infinity)
    from.fill(-1)
    goal.fill(-1)
    ends.forEach((p, i) => {
      const s = p.cell * 4 + p.dir
      if (goal[s] < 0 || ends[goal[s]].cost > p.cost) goal[s] = i
    })
    const guess = (cell: number) => {
      const x = xOf(cell)
      const y = yOf(cell)
      return JOINED * (Math.max(b.x - x, 0, x - b.x - b.width) + Math.max(b.y - y, 0, y - b.y - b.height))
    }
    const heap = new Heap()
    const startAt = new Map<number, Port>()
    for (const p of starts) {
      if (strangers(flat[p.cell], me) + strangers(upright[p.cell], me) > 0) continue
      const s = p.cell * 4 + p.dir
      if (p.cost >= best[s]) continue
      best[s] = p.cost
      startAt.set(s, p)
      heap.push(p.cost + guess(p.cell), s)
    }
    const closed = new Uint8Array(states)
    let done = -1
    let doneCost = Infinity
    while (heap.size > 0) {
      const s = heap.pop()
      if (closed[s]) continue
      closed[s] = 1
      const cell = s >> 2
      const dir = s & 3
      const cost = best[s]
      if (cost + guess(cell) >= doneCost) break
      if (goal[s] >= 0 && strangers(flat[cell], me) + strangers(upright[cell], me) === 0) {
        const total = cost + ends[goal[s]].cost
        if (total < doneCost) {
          doneCost = total
          done = s
        }
      }
      for (let turn = -1; turn <= 1; turn++) {
        const d = (dir + turn + 4) % 4
        const gx = (cell % cols) + DX[d]
        const gy = Math.floor(cell / cols) + DY[d]
        if (gx < 0 || gy < 0 || gx >= cols || gy >= rows) continue
        const next = gy * cols + gx
        if (blocked[next]) continue
        const users = d === 0 ? right[cell] : d === 2 ? right[next] : d === 1 ? below[cell] : below[next]
        if (strangers(users, me) > 0) continue
        let step = GRID * (users ? JOINED : 1) * (soft[next] ? 5 : 1)
        if (turn !== 0) step += BEND + TOUCH * (strangers(flat[cell], me) + strangers(upright[cell], me))
        else step += CROSS * strangers(d % 2 === 0 ? upright[cell] : flat[cell], me)
        const t = next * 4 + d
        if (cost + step < best[t] - 1e-9) {
          best[t] = cost + step
          from[t] = s
          heap.push(best[t] + guess(next), t)
        }
      }
    }
    if (done < 0) return null
    const path: number[] = []
    for (let s = done; s >= 0; s = from[s]) path.push(s)
    path.reverse()
    const start = startAt.get(path[0])!
    const end = ends[goal[done]]
    for (let i = 0; i < path.length; i++) {
      const cell = path[i] >> 2
      const dir = path[i] & 3
      mark(dir % 2 === 0 ? flat : upright, cell, me)
      if (i + 1 < path.length) {
        const next = path[i + 1] >> 2
        const d = path[i + 1] & 3
        mark(d % 2 === 0 ? flat : upright, cell, me)
        if (d % 2 === 0) mark(right, Math.min(cell, next), me)
        else mark(below, Math.min(cell, next), me)
      }
    }
    return straighten([start.at, ...path.map((s) => ({ x: xOf(s >> 2), y: yOf(s >> 2) })), end.at])
  }

  const length = (r: RouteRequest) => {
    const a = boxes.get(r.source)
    const b = boxes.get(r.target)
    return a && b ? Math.abs(a.x - b.x) + Math.abs(a.y - b.y) : 0
  }
  const order = requests.map((_, i) => i)
    .sort((i, j) => Number(requests[i].loop) - Number(requests[j].loop) || length(requests[i]) - length(requests[j]))
  for (const i of order) {
    const points = route(i)
    if (points) out.set(requests[i].id, points)
  }
  return out
}

function straighten(points: Point[]): Point[] {
  const out: Point[] = []
  for (const p of points) {
    const a = out.at(-2)
    const b = out.at(-1)
    if (b && b.x === p.x && b.y === p.y) continue
    if (a && b && ((a.x === b.x && b.x === p.x) || (a.y === b.y && b.y === p.y))) out[out.length - 1] = p
    else out.push(p)
  }
  return out
}

/** An SVG path through the points, with rounded corners. */
export function roundedPath(points: readonly Point[], radius = 6): string {
  if (points.length === 0) return ''
  let d = `M ${points[0].x},${points[0].y}`
  for (let i = 1; i < points.length - 1; i++) {
    const [a, b, c] = [points[i - 1], points[i], points[i + 1]]
    const before = Math.hypot(b.x - a.x, b.y - a.y)
    const after = Math.hypot(c.x - b.x, c.y - b.y)
    const r = Math.min(radius, before / 2, after / 2)
    d += ` L ${b.x - ((b.x - a.x) / before) * r},${b.y - ((b.y - a.y) / before) * r}`
    d += ` Q ${b.x},${b.y} ${b.x + ((c.x - b.x) / after) * r},${b.y + ((c.y - b.y) / after) * r}`
  }
  const last = points[points.length - 1]
  return `${d} L ${last.x},${last.y}`
}
