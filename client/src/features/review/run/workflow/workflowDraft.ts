import type { WorkflowEdgeDto, WorkflowGraphDto, WorkflowNodeDto } from '../../../../api/reviewEngine'

/**
 * GH-62 S3: the local workflow draft as pure graph edits keyed by node id (no React). The server
 * validator stays the authority (D-2); these functions only keep the edit-time invariants: unique,
 * well-formed node ids, one fixed entry step, and the server's size limits.
 */

/** `ReviewWorkflowRouting.Entry`: the first node that runs Intake. */
export const ENTRY_RUN = 'Intake'
/** The server's `ReviewWorkflowEditorService` limits. */
export const MAX_NODES = 256
export const MAX_EDGES = 1024
export const NODE_ID_PATTERN = /^[A-Za-z][A-Za-z0-9_-]*$/

export interface WorkflowDraft {
  base: WorkflowGraphDto
  graph: WorkflowGraphDto
}

export type DraftEdit = { ok: true; graph: WorkflowGraphDto } | { ok: false; error: string }

const refuse = (error: string): DraftEdit => ({ ok: false, error })

function sortedJson(value: unknown): string {
  return JSON.stringify(value, (_, item: unknown) => item && typeof item === 'object' && !Array.isArray(item)
    ? Object.fromEntries(Object.entries(item).sort(([a], [b]) => (a < b ? -1 : a > b ? 1 : 0)))
    : item)
}

/** The draft's content with stable key order; identity (revision id, hash) and derived back-edge flags are left out (D-13). */
export function canonicalGraph(graph: WorkflowGraphDto): string {
  return sortedJson({
    name: graph.name,
    sections: graph.sections,
    nodes: graph.nodes,
    edges: graph.edges.map((edge) => ({ from: edge.from, to: edge.to, label: edge.label, maxIterations: edge.maxIterations, overflow: edge.overflow ?? null, description: edge.description ?? null })),
  })
}

/** The graph's shape (steps, their order and sections, routes) without step configuration; a change shows the draft canvas (D-12). */
export function topologyKey(graph: WorkflowGraphDto): string {
  return JSON.stringify([
    graph.sections.map((section) => [section.id, section.nodeIds]),
    graph.nodes.map((node) => [node.id, node.kind, node.run]),
    graph.edges.map((edge) => [edge.from, edge.to, edge.label, edge.maxIterations, edge.overflow ?? null]),
  ])
}

export function draftDirty(draft: WorkflowDraft | undefined): boolean {
  return !!draft && draft.graph !== draft.base && canonicalGraph(draft.graph) !== canonicalGraph(draft.base)
}

export function entryNodeId(graph: WorkflowGraphDto): string | null {
  return (graph.nodes.find((node) => node.run === ENTRY_RUN) ?? graph.nodes[0])?.id ?? null
}

/** Why `id` cannot name a new step of `graph`, or null. Ids are immutable once created (D-7). */
export function nodeIdError(graph: WorkflowGraphDto, id: string): string | null {
  if (!id) return 'Enter a step id.'
  if (!NODE_ID_PATTERN.test(id)) return 'A step id starts with a letter and has only letters, digits, - and _.'
  if (graph.nodes.some((node) => node.id === id)) return `Step id ${id} is already used.`
  return null
}

/** A free kebab-case id for a new step running `run` (`RecordBaseDrift` gives `record-base-drift`, then `-2`). */
export function newNodeId(graph: WorkflowGraphDto, run: string): string {
  const stem = run.replace(/([a-z0-9])([A-Z])/g, '$1-$2').replace(/[^A-Za-z0-9_-]+/g, '-').replace(/^[^A-Za-z]+|-+$/g, '').toLowerCase() || 'step'
  const used = new Set(graph.nodes.map((node) => node.id))
  if (!used.has(stem)) return stem
  let suffix = 2
  while (used.has(`${stem}-${suffix}`)) suffix++
  return `${stem}-${suffix}`
}

/** Port of `WorkflowDefinition.BackEdges()`; the indexes of the back edges (D-15). */
export function backEdges(graph: WorkflowGraphDto): Set<number> {
  const result = new Set(graph.edges.flatMap((edge, index) => (edge.maxIterations != null ? [index] : [])))
  const outgoing = new Map<string, number[]>()
  graph.edges.forEach((edge, index) => outgoing.set(edge.from, [...(outgoing.get(edge.from) ?? []), index]))
  const state = new Map<string, 1 | 2>() // 1 on the stack, 2 done
  const targets = new Set(graph.edges.map((edge) => edge.to))
  const roots = [...graph.nodes.filter((node) => !targets.has(node.id)), ...graph.nodes].map((node) => node.id)
  const visit = (id: string) => {
    state.set(id, 1)
    for (const index of outgoing.get(id) ?? []) {
      const next = state.get(graph.edges[index].to)
      if (next === 1) result.add(index)
      else if (next === undefined) visit(graph.edges[index].to)
    }
    state.set(id, 2)
  }
  for (const root of roots) if (!state.has(root)) visit(root)
  return result
}

export function withBackEdges(graph: WorkflowGraphDto): WorkflowGraphDto {
  const back = backEdges(graph)
  return { ...graph, edges: graph.edges.map((edge, index) => (edge.isBackEdge === back.has(index) ? edge : { ...edge, isBackEdge: back.has(index) })) }
}

const edited = (graph: WorkflowGraphDto): DraftEdit => ({ ok: true, graph: withBackEdges(graph) })

export function addNode(graph: WorkflowGraphDto, node: WorkflowNodeDto, sectionId: string | null): DraftEdit {
  const idError = nodeIdError(graph, node.id)
  if (idError) return refuse(idError)
  if (graph.nodes.length >= MAX_NODES) return refuse(`A workflow has at most ${MAX_NODES} steps.`)
  if (node.run === ENTRY_RUN) return refuse('The workflow has one entry step.')
  if (sectionId !== null && !graph.sections.some((section) => section.id === sectionId)) return refuse(`Unknown section ${sectionId}.`)
  return edited({
    ...graph,
    nodes: [...graph.nodes, node],
    sections: graph.sections.map((section) => (section.id === sectionId ? { ...section, nodeIds: [...section.nodeIds, node.id] } : section)),
  })
}

/**
 * Removes a step with its incident edges, section membership and the overflow references to it (the
 * limit stays, so the validator reports `missing-overflow`); a fan-out takes its child agent with it.
 * `inputs`, join `from` and `fallback` references stay for the validator to flag (D-9).
 */
export function removeNode(graph: WorkflowGraphDto, id: string): DraftEdit {
  const node = graph.nodes.find((candidate) => candidate.id === id)
  if (!node) return refuse(`Unknown step ${id}.`)
  if (id === entryNodeId(graph)) return refuse('The entry step cannot be deleted.')
  const removed = new Set([id])
  const child = node.kind === 'FanOut' ? node.params.node : undefined
  if (typeof child === 'string' && graph.nodes.some((candidate) => candidate.id === child && candidate.kind === 'Agent')) removed.add(child)
  return edited({
    ...graph,
    nodes: graph.nodes.filter((candidate) => !removed.has(candidate.id)),
    sections: graph.sections.map((section) => (section.nodeIds.some((member) => removed.has(member))
      ? { ...section, nodeIds: section.nodeIds.filter((member) => !removed.has(member)) }
      : section)),
    edges: graph.edges
      .filter((edge) => !removed.has(edge.from) && !removed.has(edge.to))
      .map((edge) => (edge.overflow && removed.has(edge.overflow) ? { ...edge, overflow: null } : edge)),
  })
}

/** Up/Down within the step's section (or among the steps in none), or into another section or none (D-11). */
export function moveNode(graph: WorkflowGraphDto, id: string, move: 'up' | 'down' | { section: string | null }): DraftEdit {
  if (!graph.nodes.some((node) => node.id === id)) return refuse(`Unknown step ${id}.`)
  const home = graph.sections.find((section) => section.nodeIds.includes(id)) ?? null
  if (typeof move === 'object') {
    if (move.section !== null && !graph.sections.some((section) => section.id === move.section)) return refuse(`Unknown section ${move.section}.`)
    return edited({
      ...graph,
      sections: graph.sections.map((section) => {
        const nodeIds = section.nodeIds.filter((member) => member !== id)
        if (section.id === move.section) nodeIds.push(id)
        return nodeIds.length === section.nodeIds.length && section.id !== move.section ? section : { ...section, nodeIds }
      }),
    })
  }
  const step = move === 'up' ? -1 : 1
  if (home) {
    const at = home.nodeIds.indexOf(id)
    const to = at + step
    if (to < 0 || to >= home.nodeIds.length) return { ok: true, graph }
    const nodeIds = [...home.nodeIds]
    ;[nodeIds[at], nodeIds[to]] = [nodeIds[to], nodeIds[at]]
    return edited({ ...graph, sections: graph.sections.map((section) => (section === home ? { ...section, nodeIds } : section)) })
  }
  const sectioned = new Set(graph.sections.flatMap((section) => section.nodeIds))
  const loose = graph.nodes.flatMap((node, index) => (sectioned.has(node.id) ? [] : [index]))
  const at = loose.findIndex((index) => graph.nodes[index].id === id)
  const other = loose[at + step]
  if (other === undefined) return { ok: true, graph }
  const nodes = [...graph.nodes]
  ;[nodes[loose[at]], nodes[other]] = [nodes[other], nodes[loose[at]]]
  return edited({ ...graph, nodes })
}

/** Appends a route; edge order has no runtime effect in a valid graph (D-10). */
export function addEdge(graph: WorkflowGraphDto, edge: Omit<WorkflowEdgeDto, 'isBackEdge'>): DraftEdit {
  if (graph.edges.length >= MAX_EDGES) return refuse(`A workflow has at most ${MAX_EDGES} routes.`)
  const ids = new Set(graph.nodes.map((node) => node.id))
  if (!ids.has(edge.from) || !ids.has(edge.to)) return refuse('A route joins two existing steps.')
  return edited({ ...graph, edges: [...graph.edges, { ...edge, isBackEdge: false }] })
}

export function updateEdge(graph: WorkflowGraphDto, index: number, patch: Partial<Omit<WorkflowEdgeDto, 'from' | 'isBackEdge'>>): DraftEdit {
  const edge = graph.edges[index]
  if (!edge) return refuse(`Unknown route ${index}.`)
  if (patch.to !== undefined && !graph.nodes.some((node) => node.id === patch.to)) return refuse(`Unknown step ${patch.to}.`)
  return edited({ ...graph, edges: graph.edges.map((candidate, at) => (at === index ? { ...candidate, ...patch } : candidate)) })
}

export function removeEdge(graph: WorkflowGraphDto, index: number): DraftEdit {
  if (!graph.edges[index]) return refuse(`Unknown route ${index}.`)
  return edited({ ...graph, edges: graph.edges.filter((_, at) => at !== index) })
}

export interface FieldChange {
  field: string
  before: string | undefined
  after: string | undefined
}

export interface IndexedEdge {
  edge: WorkflowEdgeDto
  /** its index in the graph it belongs to (the base for a removed route, the draft otherwise) */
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

const text = (value: unknown) => (value === undefined || value === null ? undefined : typeof value === 'string' ? value : JSON.stringify(value))

function nodeFieldChanges(before: WorkflowNodeDto, after: WorkflowNodeDto): FieldChange[] {
  const fields: FieldChange[] = []
  if (before.kind !== after.kind) fields.push({ field: 'Kind', before: before.kind, after: after.kind })
  if (before.run !== after.run) fields.push({ field: 'Run', before: text(before.run), after: text(after.run) })
  if (before.description !== after.description) fields.push({ field: 'Description', before: text(before.description), after: text(after.description) })
  for (const field of [...new Set([...Object.keys(before.params), ...Object.keys(after.params)])].sort()) {
    const was = JSON.stringify(before.params[field])
    const now = JSON.stringify(after.params[field])
    if (was !== now) fields.push({ field, before: was, after: now })
  }
  return fields
}

function edgeFieldChanges(before: WorkflowEdgeDto, after: WorkflowEdgeDto): FieldChange[] {
  return (['maxIterations', 'overflow', 'description'] as const).flatMap((field) => {
    const was = text(before[field])
    const now = text(after[field])
    return was === now ? [] : [{ field, before: was, after: now }]
  })
}

const routeKey = (edge: WorkflowEdgeDto) => `${edge.from}\n${edge.to}\n${edge.label ?? ''}`

function sectionOf(graph: WorkflowGraphDto): Map<string, string> {
  const result = new Map<string, string>()
  for (const section of graph.sections) for (const id of section.nodeIds) if (!result.has(id)) result.set(id, section.id)
  return result
}

/** Steps by id and routes by from, to and label, from `base` to `draft` (D-14). */
export function structuralDiff(base: WorkflowGraphDto, draft: WorkflowGraphDto): StructuralDiff {
  const baseNodes = new Map(base.nodes.map((node) => [node.id, node]))
  const draftIds = new Set(draft.nodes.map((node) => node.id))
  const changedNodes = draft.nodes.flatMap((node) => {
    const before = baseNodes.get(node.id)
    const fields = before ? nodeFieldChanges(before, node) : []
    return fields.length > 0 ? [{ id: node.id, fields }] : []
  })

  // routes with the same key pair up in order; the rest were added or removed
  const unmatched = new Map<string, IndexedEdge[]>()
  base.edges.forEach((edge, index) => unmatched.set(routeKey(edge), [...(unmatched.get(routeKey(edge)) ?? []), { edge, index }]))
  const addedEdges: IndexedEdge[] = []
  const changedEdges: StructuralDiff['changedEdges'] = []
  draft.edges.forEach((edge, index) => {
    const before = unmatched.get(routeKey(edge))?.shift()
    if (!before) return addedEdges.push({ edge, index })
    const fields = edgeFieldChanges(before.edge, edge)
    if (fields.length > 0) changedEdges.push({ edge, index, fields })
  })
  const removedEdges = [...unmatched.values()].flat().sort((a, b) => a.index - b.index)

  const baseSections = sectionOf(base)
  const draftSections = sectionOf(draft)
  const sectionMoves = draft.nodes.flatMap((node) => {
    if (!baseNodes.has(node.id)) return []
    const before = baseSections.get(node.id) ?? null
    const after = draftSections.get(node.id) ?? null
    return before === after ? [] : [{ nodeId: node.id, before, after }]
  })

  return {
    addedNodes: draft.nodes.filter((node) => !baseNodes.has(node.id)),
    removedNodes: base.nodes.filter((node) => !draftIds.has(node.id)),
    changedNodes,
    addedEdges,
    removedEdges,
    changedEdges,
    sectionMoves,
  }
}
