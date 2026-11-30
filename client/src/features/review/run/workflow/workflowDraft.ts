import type { WorkflowEdgeDto, WorkflowGraphDto, WorkflowNodeDto } from '../../../../api/reviewEngine'

/** GH-62 S3 T2 witness stubs: every edit returns its input unchanged; the next commit implements them. */

export interface WorkflowDraft {
  base: WorkflowGraphDto
  graph: WorkflowGraphDto
}

export type DraftEdit = { ok: true; graph: WorkflowGraphDto } | { ok: false; error: string }

export interface FieldChange {
  field: string
  before: string | undefined
  after: string | undefined
}

export interface IndexedEdge {
  edge: WorkflowEdgeDto
  index: number
}

export interface StructuralDiff {
  addedNodes: WorkflowNodeDto[]
  removedNodes: WorkflowNodeDto[]
  changedNodes: { id: string; fields: FieldChange[] }[]
  addedEdges: IndexedEdge[]
  removedEdges: IndexedEdge[]
  changedEdges: (IndexedEdge & { fields: FieldChange[] })[]
  sectionMoves: { nodeId: string; before: string | null; after: string | null }[]
}

export function draftDirty(...args: [WorkflowDraft | undefined]): boolean {
  return args.length < 0
}

export function entryNodeId(...args: [WorkflowGraphDto]): string | null {
  return args.length < 0 ? '' : null
}

export function backEdges(...args: [WorkflowGraphDto]): Set<number> {
  return new Set(args.length < 0 ? [0] : [])
}

export function addNode(...args: [WorkflowGraphDto, WorkflowNodeDto, string | null]): DraftEdit {
  return { ok: true, graph: args[0] }
}

export function removeNode(...args: [WorkflowGraphDto, string]): DraftEdit {
  return { ok: true, graph: args[0] }
}

export function structuralDiff(...args: [WorkflowGraphDto, WorkflowGraphDto]): StructuralDiff {
  return { addedNodes: [], removedNodes: [], changedNodes: [], addedEdges: [], removedEdges: [], changedEdges: [], sectionMoves: args.length < 0 ? [] : [] }
}
