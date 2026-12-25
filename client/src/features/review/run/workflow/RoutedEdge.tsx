import { BaseEdge, EdgeLabelRenderer, type Edge, type EdgeProps } from '@xyflow/react'
import { roundedPath, type Point } from './edgeRouter'

export type RoutedEdgeData = { points: Point[]; labelAt: Point | null; label: string; color: string; strong: boolean }
export type RoutedFlowEdge = Edge<RoutedEdgeData, 'routed'>

/** A line whose way was worked out by the layout (`graphLayoutNext`), with its label where the layout found room. */
export function RoutedEdgeView({ id, data, markerEnd, style }: EdgeProps<RoutedFlowEdge>) {
  if (!data) return null
  return (
    <>
      <BaseEdge id={id} path={roundedPath(data.points)} markerEnd={markerEnd} style={style} />
      {data.label && data.labelAt && (
        <EdgeLabelRenderer>
          <div className="nodrag nopan" style={{
            position: 'absolute', transform: `translate(-50%, -50%) translate(${data.labelAt.x}px, ${data.labelAt.y}px)`, fontSize: 10.5,
              lineHeight: '14px',
            fontWeight: data.strong ? 700 : 500, padding: '0 5px', borderRadius: 7, background: 'var(--mantine-color-dark-7)',
              color: data.color,
            whiteSpace: 'nowrap', pointerEvents: 'all',
          }}>
            {data.label}
          </div>
        </EdgeLabelRenderer>
      )}
    </>
  )
}
