import { Badge, Group, SegmentedControl, Text } from '@mantine/core'
import { Handle, MarkerType, Position, ReactFlow, type Dimensions, type Edge, type Node, type NodeProps, type NodeTypes, type ReactFlowInstance } from '@xyflow/react'
import '@xyflow/react/dist/style.css'
import { useEffect, useMemo, useState, type KeyboardEvent } from 'react'
import type { DeckBlock, DeckFlowNode } from './deckApi'
import { flowView, layout, STATE_COLORS, subtitle } from './flowLayout'

type FlowBlock = Extract<DeckBlock, { type: 'flow' }>

interface DeckNodeData extends Record<string, unknown> {
  node: DeckFlowNode
  onOpen: (node: DeckFlowNode) => void
}

function DeckFlowNodeView({ data }: NodeProps<Node<DeckNodeData>>) {
  const { node, onOpen } = data
  const colors = STATE_COLORS[node.state]
  const open = (event: KeyboardEvent) => {
    if (event.key === 'Enter') {
      event.preventDefault()
      event.stopPropagation()
      onOpen(node)
    }
  }
  return (
    <div
      role="button"
      tabIndex={0}
      aria-label={`${node.label} (${node.state})`}
      title={[node.label, [node.state, node.symbol, node.provenance].filter(Boolean).join(' · ')].join('\n')}
      onKeyDown={open}
      data-testid={`flow-node-${node.id}`}
      data-state={node.state}
      style={{ width: 190, padding: '6px 8px', borderRadius: 8, border: `2px solid ${colors.border}`, background: colors.background, cursor: 'pointer' }}
    >
      <Handle type="target" position={Position.Left} style={{ opacity: 0 }} />
      <Text size="sm" fw={500} style={{ overflowWrap: 'anywhere' }}>
        {node.label}
      </Text>
      <Text size="xs" c="dimmed" style={{ overflowWrap: 'anywhere' }}>
        {subtitle(node)}
      </Text>
      <Handle type="source" position={Position.Right} style={{ opacity: 0 }} />
    </div>
  )
}

const NODE_TYPES: NodeTypes = { deck: DeckFlowNodeView }

/**
 * GitHub #221: a flow diagram on `@xyflow/react`: nodes coloured by state, a Before/After switch (the B key flips it in the deck
 * shell), and a node click or Enter opening the side drawer with the hunks it refers to.
 */
export function FlowDiagram({
  block,
  after,
  combined = false,
  onAfterChange,
  onOpen,
}: {
  block: FlowBlock
  after: boolean
  combined?: boolean
  onAfterChange: (after: boolean) => void
  onOpen: (node: DeckFlowNode) => void
}) {
  const [sizes, setSizes] = useState(() => new Map<string, Dimensions>())
  const [flow, setFlow] = useState<ReactFlowInstance<Node<DeckNodeData>>>()
  const { nodes, edges } = useMemo(() => {
    const view = flowView(block, after, combined)
    const at = layout(view.nodes, view.edges, sizes)
    const flowNodes: Node<DeckNodeData>[] = view.nodes.map((n) => ({
      id: n.id,
      type: 'deck',
      position: at.get(n.id) ?? { x: 0, y: 0 },
      measured: sizes.get(n.id),
      data: { node: n, onOpen },
      draggable: false,
    }))
    const flowEdges: Edge[] = view.edges.map((e, i) => ({
      id: `${e.from}-${e.to}-${i}`,
      source: e.from,
      target: e.to,
      markerEnd: { type: MarkerType.ArrowClosed },
      style: { stroke: STATE_COLORS[e.state]?.border ?? '#888', strokeWidth: 2, strokeDasharray: e.state === 'same' ? undefined : '6 3' },
    }))
    return { nodes: flowNodes, edges: flowEdges }
  }, [block, after, combined, onOpen, sizes])

  useEffect(() => {
    if (nodes.length && nodes.every((node) => node.measured)) void flow?.fitView()
  }, [flow, nodes])

  return (
    <div data-testid={`flow-${block.id}`}>
      <Group justify="space-between" mb={6}>
        <Group gap={6}>
          {(['added', 'changed', 'removed'] as const).map((state) => (
            <Badge key={state} size="xs" variant="outline" style={{ borderColor: STATE_COLORS[state].border }} tt="none">
              {state}
            </Badge>
          ))}
        </Group>
        {!combined && (
          <SegmentedControl
            size="xs"
            aria-label="Before or after"
            value={after ? 'after' : 'before'}
            onChange={(value) => onAfterChange(value === 'after')}
            data={[
              { value: 'before', label: 'Before' },
              { value: 'after', label: 'After (B)' },
            ]}
            data-testid="flow-toggle"
          />
        )}
      </Group>
      <div style={{ height: 320, border: '1px solid var(--mantine-color-default-border)', borderRadius: 8 }}>
        <ReactFlow
          nodes={nodes}
          edges={edges}
          nodeTypes={NODE_TYPES}
          onNodeClick={(_, node) => onOpen(node.data.node)}
          onInit={setFlow}
          onNodesChange={(changes) => {
            const measured = changes.flatMap((change) =>
              change.type === 'dimensions' && change.dimensions ? [[change.id, change.dimensions] as const] : [],
            )
            if (measured.length) setSizes((current) => new Map([...current, ...measured]))
          }}
          nodesDraggable={false}
          nodesConnectable={false}
          proOptions={{ hideAttribution: true }}
        />
      </div>
    </div>
  )
}
