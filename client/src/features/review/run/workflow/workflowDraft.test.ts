import { expect, test } from 'vitest'
import type { WorkflowGraphDto, WorkflowNodeDto } from '../../../../api/reviewEngine'
import { DEFAULT_WORKFLOW } from '../../fake/workflowSeed'
import { addNode, backEdges, draftDirty, entryNodeId, removeNode, structuralDiff } from './workflowDraft'

const seed = DEFAULT_WORKFLOW
const step = (id: string, run: string): WorkflowNodeDto => ({ id, kind: 'Code', run, description: null, params: {} })
const pairs = (graph: WorkflowGraphDto) => graph.edges.map((edge) => edge.from + ' -> ' + edge.to)

test('GH62_S3_remove_node_drops_incident_edges_section_entry_and_overflow_reference', () => {
  const graph: WorkflowGraphDto = {
    ...seed,
    edges: seed.edges.map((edge) => edge.from === 'await-fixes' && edge.to === 'intake' ? { ...edge, overflow: 'human-review' } : edge),
  }
  const result = removeNode(graph, 'human-review')
  expect(result.ok).toBe(true)
  if (!result.ok) return
  const edited = result.graph
  expect(edited.nodes.map((node) => node.id)).not.toContain('human-review')
  expect(edited.nodes).toHaveLength(seed.nodes.length - 1)
  expect(edited.edges.filter((edge) => edge.from === 'human-review' || edge.to === 'human-review')).toEqual([])
  expect(edited.edges).toHaveLength(seed.edges.length - 3)
  expect(edited.sections.find((section) => section.id === 'decide')?.nodeIds).not.toContain('human-review')
  const limited = edited.edges.find((edge) => edge.from === 'await-fixes' && edge.to === 'intake')
  expect(limited).toMatchObject({ overflow: null, maxIterations: 20 })
  expect(draftDirty({ base: graph, graph: edited })).toBe(true)
  expect(graph.nodes.map((node) => node.id)).toContain('human-review')
})

test('GH62_S3_remove_fan_out_drops_its_child_agent', () => {
  const result = removeNode(seed, 'review')
  expect(result.ok).toBe(true)
  if (!result.ok) return
  const ids = result.graph.nodes.map((node) => node.id)
  expect(ids).not.toContain('review')
  expect(ids).not.toContain('reviewer')
  expect(result.graph.sections.find((section) => section.id === 'review')?.nodeIds).toEqual(['collate', 'verify', 'publish'])
  expect(pairs(result.graph)).not.toContain('packs -> review')
  expect(pairs(result.graph)).not.toContain('review -> collate')
  // a join's `from` is left for the validator to flag (D-9)
  expect(result.graph.nodes.find((node) => node.id === 'collate')?.params.from).toBe('review')
})

test('GH62_S3_add_node_refuses_a_duplicate_or_invalid_id_and_the_entry_cannot_be_removed', () => {
  expect(entryNodeId(seed)).toBe('intake')
  expect(addNode(seed, step('delta', 'RecordBaseDrift'), 'intake').ok).toBe(false)
  expect(addNode(seed, step('1st-note', 'RecordBaseDrift'), 'intake').ok).toBe(false)
  expect(addNode(seed, step('note publish', 'RecordBaseDrift'), 'intake').ok).toBe(false)
  expect(addNode(seed, step('intake-2', 'Intake'), null).ok).toBe(false)
  expect(removeNode(seed, 'intake').ok).toBe(false)
  expect(draftDirty({ base: seed, graph: seed })).toBe(false)

  const added = addNode(seed, step('note-publish', 'RecordBaseDrift'), 'review')
  expect(added.ok).toBe(true)
  if (!added.ok) return
  expect(added.graph.nodes.at(-1)?.id).toBe('note-publish')
  expect(added.graph.sections.find((section) => section.id === 'review')?.nodeIds.at(-1)).toBe('note-publish')
  expect(draftDirty({ base: seed, graph: added.graph })).toBe(true)
})

test('GH62_S3_back_edges_match_the_server_rule_on_the_default_graph', () => {
  // WorkflowDefinition.BackEdges(): limited edges, plus every edge that closes a cycle in a depth-first
  // walk from the nodes with no incoming edge, then every node, in declaration order. The fake seed's
  // hand-written flags miss the two cycles the server's walk also closes through update-branch.
  const closes = new Set(['update-branch -> await-merge', 'await-fixes -> update-branch'])
  const expected = seed.edges.flatMap((edge, index) => edge.isBackEdge || closes.has(edge.from + ' -> ' + edge.to) ? [index] : [])
  expect([...backEdges(seed)].sort((a, b) => a - b)).toEqual(expected)

  // declaration order decides which edge of a cycle is the back edge
  const cycle: WorkflowGraphDto = {
    ...seed,
    sections: [],
    nodes: [step('a', 'Intake'), step('b', 'Delta'), step('c', 'Publish')],
    edges: [
      { from: 'b', to: 'c', label: null, maxIterations: null, isBackEdge: false },
      { from: 'c', to: 'b', label: null, maxIterations: null, isBackEdge: false },
      { from: 'a', to: 'b', label: null, maxIterations: 3, isBackEdge: false },
    ],
  }
  expect([...backEdges(cycle)].sort((a, b) => a - b)).toEqual([1, 2])
})

test('GH62_S3_structural_diff_lists_added_and_removed_steps_and_changed_routes', () => {
  const removed = removeNode(seed, 'record-drift')
  expect(removed.ok).toBe(true)
  if (!removed.ok) return
  const added = addNode(removed.graph, step('note-publish', 'RecordBaseDrift'), 'review')
  expect(added.ok).toBe(true)
  if (!added.ok) return
  const draft: WorkflowGraphDto = {
    ...added.graph,
    nodes: added.graph.nodes.map((node) => node.id === 'delta' ? { ...node, run: 'SimpleChange' } : node),
    edges: added.graph.edges.map((edge) => edge.from === 'await-fixes' && edge.to === 'intake' ? { ...edge, maxIterations: 5 } : edge),
    sections: added.graph.sections.map((section) => section.id === 'decide'
      ? { ...section, nodeIds: section.nodeIds.filter((id) => id !== 'bot-approve') }
      : section.id === 'branch' ? { ...section, nodeIds: [...section.nodeIds, 'bot-approve'] } : section),
  }

  const diff = structuralDiff(seed, draft)
  expect(diff.addedNodes.map((node) => node.id)).toEqual(['note-publish'])
  expect(diff.removedNodes.map((node) => node.id)).toEqual(['record-drift'])
  expect(diff.changedNodes.map((change) => [change.id, change.fields.map((field) => field.field)])).toEqual([['delta', ['Run']]])
  expect(diff.removedEdges.map(({ edge }) => edge.from + ' -> ' + edge.to)).toEqual(['await-fixes -> record-drift', 'record-drift -> await-fixes'])
  expect(diff.addedEdges).toEqual([])
  expect(diff.changedEdges).toHaveLength(1)
  expect(diff.changedEdges[0]).toMatchObject({
    index: draft.edges.findIndex((edge) => edge.from === 'await-fixes' && edge.to === 'intake'),
    fields: [{ field: 'maxIterations', before: '20', after: '5' }],
  })
  expect(diff.sectionMoves).toEqual([{ nodeId: 'bot-approve', before: 'decide', after: 'branch' }])
  expect(structuralDiff(seed, seed)).toMatchObject({ addedNodes: [], removedNodes: [], changedNodes: [], addedEdges: [], removedEdges: [], changedEdges: [], sectionMoves: [] })
})
