import type { DeckBlock, DeckFlowNode, DeckNodeState } from './deckApi'

type FlowBlock = Extract<DeckBlock, { type: 'flow' }>

/** A node's fill and border by state: added green, changed amber, removed red, same neutral. */
export const STATE_COLORS: Record<DeckNodeState, { border: string; background: string }> = {
  added: { border: '#2f9e44', background: 'rgba(47,158,68,0.18)' },
  changed: { border: '#e8a10a', background: 'rgba(232,161,10,0.18)' },
  removed: { border: '#e03131', background: 'rgba(224,49,49,0.18)' },
  same: { border: 'var(--mantine-color-default-border)', background: 'var(--mantine-color-body)' },
}

/** Story shows the whole path. Ordinary flows show one side of the change. */
export function flowView(block: FlowBlock, after: boolean, combined = false) {
  const visible = (state: DeckNodeState) => combined || state !== (after ? 'removed' : 'added')
  const nodes = block.nodes.filter((n) => visible(n.state))
  const ids = new Set(nodes.map((n) => n.id))
  const edges = block.edges.filter((e) => ids.has(e.from) && ids.has(e.to) && visible(e.state))
  return { nodes, edges }
}

/** A left-to-right layered layout: each node's column is its longest path from a source. */
export function layout(nodes: DeckFlowNode[], edges: { from: string; to: string }[], sizes: ReadonlyMap<string, { height: number }>) {
  const depth = new Map(nodes.map((n) => [n.id, 0]))
  for (let pass = 0; pass < nodes.length; pass++)
    for (const e of edges) {
      const next = (depth.get(e.from) ?? 0) + 1
      if (next < nodes.length && next > (depth.get(e.to) ?? 0)) depth.set(e.to, next)
    }
  const nextY = new Map<number, number>()
  return new Map(
    nodes.map((n) => {
      const column = depth.get(n.id) ?? 0
      const y = nextY.get(column) ?? 0
      // Keep the usual spacing for short steps and leave a gap below wrapped labels.
      nextY.set(column, y + Math.max(90, (sizes.get(n.id)?.height ?? 0) + 16))
      return [n.id, { x: column * 230, y }] as const
    }),
  )
}

/**
 * GitHub #318: the node's second line in its 190px box: the state, the symbol unless the label already names it, the provenance
 * only when it is not verified, and the hunk count. The full detail is in the node's tooltip.
 */
export function subtitle(node: DeckFlowNode): string {
  const symbol = node.symbol && !node.label.toLowerCase().includes(node.symbol.toLowerCase()) ? node.symbol : null
  const hunks = node.hunks.length > 0 ? `${node.hunks.length} hunk${node.hunks.length > 1 ? 's' : ''}` : null
  return [node.state, symbol, node.provenance === 'verified' ? null : node.provenance, hunks].filter(Boolean).join(' · ')
}
